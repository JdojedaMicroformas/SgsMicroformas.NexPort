using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace NexPort;

public sealed record Root(string Site, string App, string Folder);
public sealed record Finding(string Login, string Database, string Server, string Status, bool Block = false);
public sealed record Item(Root Root, string Path, string Hash, Finding Result);
public sealed record Profile(string Machine, string Source, string Target)
{
    public static Match Endpoint(string text)
    {
        var m = Regex.Match(text, @"^(?:tcp:)?(?<host>[a-z0-9][a-z0-9.-]*)(?:\\(?<instance>[a-z0-9_$-]+))?(?:,(?<port>\d{1,5}))?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success || text.Length > 180 ||
            (m.Groups["port"].Success && int.Parse(m.Groups["port"].Value) is 0 or > 65535))
            throw new InvalidOperationException(@"Usa un host, host\instancia o host,puerto válido.");
        return m;
    }

    public void Validate()
    {
        if (!Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El equipo esperado no coincide con el equipo actual.");
        Endpoint(Source);
        Endpoint(Target);
    }
}

public sealed record Review(Profile Profile, Root[] Roots, Item[] Items)
{
    public const string Ready = "Preparar";
    public string[] Logins => Items.Where(i => i.Result.Status == Ready).Select(i => i.Result.Login)
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    public bool CanPrepare => Logins.Length > 0 && !Items.Any(i => i.Result.Block);
}

public static class Settings
{
    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    public static Finding Pending(string why) => new("", "", "", why, true);

    // Captura los límites de cada valor sin normalizar los demás campos de la cadena.
    static readonly Regex Field = new("""
        \G[;\s]*(?<key>[^=;]+?)\s*=\s*(?<value>"(?:[^"]|"")*"|'(?:[^']|'')*'|[^;'"][^;]*|)\s*(?:;|$)
        """, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    static string? Inspect(string value, string key, Profile p, List<Finding> results,
        IReadOnlyDictionary<string, string>? passwords, bool connectionSection)
    {
        bool refers = value.Contains(p.Source, StringComparison.OrdinalIgnoreCase) ||
                      value.Contains(p.Target, StringComparison.OrdinalIgnoreCase);
        bool candidate = Regex.IsMatch(value, @"(?i)(?:^|;)\s*(server|data source|address|addr|network address|initial catalog|database|uid|user id|provider connection string)\s*=");
        if (!candidate)
        {
            if (refers || connectionSection || key.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(value, @"(?i)^(?:enc[:(]|@Microsoft.KeyVault|\$\{|%[^%]+%|AQAAANCM)"))
                results.Add(Pending("Referencia externa, cifrada o incompleta"));
            return null;
        }

        SqlConnectionStringBuilder sql;
        try { sql = new(value); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            results.Add(Pending("Cadena ambigua o proveedor no admitido"));
            return null;
        }
        string user = sql.UserID, db = sql.InitialCatalog, server = sql.DataSource;
        if (new[] { user, db, server }.Any(s => s.Length > 180 || s.Any(char.IsControl) || s.IndexOfAny([';', '=']) >= 0))
        {
            results.Add(Pending("Identificador no admitido"));
            return null;
        }
        if (sql.IntegratedSecurity && user == "" && sql.Password == "")
        {
            results.Add(new("", db, server, "Integrada • se conserva"));
            return null;
        }
        var fields = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        int end = 0;
        foreach (Match m in Field.Matches(value))
        {
            string name = m.Groups["key"].Value.Trim().ToLowerInvariant() switch
            {
                "server" or "data source" or "addr" or "address" or "network address" => "server",
                "uid" or "user id" or "user" => "user",
                "database" or "initial catalog" => "db",
                "password" or "pwd" => "password",
                _ => m.Groups["key"].Value.Trim()
            };
            if (!fields.TryAdd(name, m.Groups["value"])) break;
            end = m.Index + m.Length;
        }
        if (value[end..].Trim(' ', ';', '\t', '\r', '\n') != "" || new[] { "server", "db", "user", "password" }.Any(k => !fields.ContainsKey(k)) ||
            sql.IntegratedSecurity || sql.FailoverPartner != "" || sql.AttachDBFilename != "" ||
            sql.Authentication is not (SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword) ||
            user.Trim() != user || user.Length is 0 or > 128 || db.Length == 0 || sql.Password.Length == 0 ||
            Regex.IsMatch(value, @"(?i)\$\{|%\w+%|@Microsoft.KeyVault") ||
            Regex.IsMatch(sql.Password, @"(?i)^(enc[:(]|AQAAANCM|\*{3,}|#\{|\$\()"))
        {
            results.Add(new(user, db, server, "Revisar credenciales o campos ambiguos", true));
            return null;
        }

        static string Clean(string s) => Regex.Replace(s, "^tcp:", "", RegexOptions.IgnoreCase);
        bool matches = Clean(server).Equals(Clean(p.Source), StringComparison.OrdinalIgnoreCase) ||
                       Clean(server).Equals(Clean(p.Target), StringComparison.OrdinalIgnoreCase);
        if (!matches || !db.Equals(LocalProfile.Current.Database, StringComparison.OrdinalIgnoreCase))
        {
            results.Add(new(user, db, server, "Fuera del alcance"));
            return null;
        }
        results.Add(new(user, db, server, Review.Ready));
        if (passwords == null || !passwords.ContainsKey(user)) return null;
        foreach (string k in new[] { "server", "password" }.OrderByDescending(k => fields[k].Index))
        {
            var g = fields[k];
            var replacement = k == "server" ? p.Target : passwords[user];
            if (g.Value[0] is '"' or '\'') replacement = g.Value[0] + replacement + g.Value[0];
            value = value.Remove(g.Index, g.Length).Insert(g.Index, replacement);
        }
        var check = new SqlConnectionStringBuilder(value);
        if (check.Password != passwords[user] || check.DataSource != p.Target || check.UserID != user || check.InitialCatalog != db)
            throw new InvalidDataException();
        return value;
    }

    public static (List<Finding> Findings, byte[] Data) Read(byte[] raw, Profile p,
        IReadOnlyDictionary<string, string>? passwords = null)
    {
        Encoding encoding = raw.AsSpan().StartsWith(Encoding.Unicode.Preamble) ? new UnicodeEncoding(false, true, true)
            : raw.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble) ? new UnicodeEncoding(true, true, true)
            : new UTF8Encoding(raw.AsSpan().StartsWith(Encoding.UTF8.Preamble), true);
        var bytes = Encoding.UTF8.GetBytes(encoding.GetString(raw, encoding.Preamble.Length, raw.Length - encoding.Preamble.Length));
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        var results = new List<Finding>();
        using var output = new MemoryStream();
        int cursor = 0;
        var keys = new Stack<HashSet<string>>();
        keys.Push(new(StringComparer.OrdinalIgnoreCase));
        string key = "";
        int section = -1;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    key = reader.GetString()!;
                    if (!keys.Peek().Add(key)) results.Add(Pending("Clave JSON duplicada"));
                    break;
                case JsonTokenType.StartArray:
                case JsonTokenType.StartObject:
                    if (key.Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase)) section = reader.CurrentDepth;
                    if (reader.TokenType == JsonTokenType.StartObject) keys.Push(new(StringComparer.OrdinalIgnoreCase));
                    key = "";
                    break;
                case JsonTokenType.EndArray:
                case JsonTokenType.EndObject:
                    if (section == reader.CurrentDepth) section = -1;
                    if (reader.TokenType == JsonTokenType.EndObject) keys.Pop();
                    break;
                case JsonTokenType.String:
                    string? replacement = Inspect(reader.GetString()!, key, p, results, passwords, section >= 0);
                    if (replacement != null)
                    {
                        output.Write(bytes, cursor, (int)reader.TokenStartIndex - cursor);
                        output.Write(JsonSerializer.SerializeToUtf8Bytes(replacement));
                        cursor = (int)reader.BytesConsumed;
                    }
                    break;
                default:
                    if (section >= 0) results.Add(Pending("Referencia sin valor SQL"));
                    break;
            }
        }
        if (keys.Count != 0) throw new JsonException();
        if (results.Count == 0) results.Add(new("", "", "", "Sin referencias"));
        if (cursor == 0) return (results, raw);
        output.Write(bytes, cursor, bytes.Length - cursor);
        return (results, [.. encoding.Preamble, .. encoding.GetBytes(Encoding.UTF8.GetString(output.ToArray()))]);
    }
}
