using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace NexPort.Tests;

public class OfflineTests(ITestOutputHelper output) : IDisposable
{
    readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("NexPort-Test-");
    readonly Profile profile = new(Environment.MachineName, "192.0.2.10", "192.0.2.20,1433");
    public void Dispose() => temp.Delete(true);
    static string Config(Root root) => Path.Combine(root.Folder, "appsettings.json");
    static string Code(string folder) => Regex.Match(File.ReadAllText(Path.Combine(folder, Packages.Batch)), LocalProfile.Current.Database + @"-[A-F0-9]{32}").Value;
    static string Hash(string file) => Settings.Hash(File.ReadAllBytes(file));

    [Fact]
    public void ScriptsParseWithSqlServer2017Grammar()
    {
        var review = Inventory.Scan(profile, Demo.Create(temp.FullName));
        var folder = Packages.Prepare(review, temp.FullName);
        foreach (var name in new[] { Packages.Diagnostic, Packages.Batch })
        {
            using var input = File.OpenText(Path.Combine(folder, name));
            new TSql140Parser(true).Parse(input, out var errors);
            Assert.Empty(errors.Select(e => $"Error {e.Number}, línea {e.Line}"));
        }
    }

    [Fact]
    public void PreservesUtf16AndQuotedValues()
    {
        var text = $$"""
            { // prueba
              "Datos": "Data Source=192.0.2.10;UID=demo;Pwd='vieja;con;separador';Initial Catalog={{LocalProfile.Current.Database}};Application Name=Prueba;",
              "Otro": "texto con espacios",
            }
            """;
        byte[] input = [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)];
        var result = Settings.Read(input, profile, new Dictionary<string, string> { { "demo", "Prueba_123" } });
        Assert.Equal(Review.Ready, Assert.Single(result.Findings).Status);
        Assert.True(result.Data.AsSpan().StartsWith(Encoding.Unicode.Preamble));
        var value = Encoding.Unicode.GetString(result.Data, 2, result.Data.Length - 2);
        Assert.Contains("Application Name=Prueba;", value);
        Assert.Contains("Prueba_123", value);
        Assert.Contains("// prueba", value);
        Assert.DoesNotContain("vieja", value);
    }

    [Fact]
    public void PreviewAndPrepareLeaveBothOriginalsIntact()
    {
        var roots = Demo.Create(temp.FullName);
        var files = roots.Select(Config).ToArray();
        var hashes = files.Select(Hash).ToArray();
        var dates = files.Select(File.GetLastWriteTimeUtc).ToArray();
        var review = Inventory.Scan(profile, roots);
        Assert.Single(review.Logins);
        Assert.Equal(2, review.Items.Length);
        Assert.Equal(hashes, files.Select(Hash));
        var folder = Packages.Prepare(review, temp.FullName);
        Assert.Equal(4, Directory.GetFiles(folder).Length);
        Assert.True(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);
        Assert.Equal(hashes, files.Select(Hash));
        Assert.Equal(dates, files.Select(File.GetLastWriteTimeUtc));
        for (int i = 0; i < files.Length; i++)
            output.WriteLine($"{roots[i].App} antes={hashes[i]} después={Hash(files[i])}");
        var batch = File.ReadAllText(Path.Combine(folder, Packages.Batch));
        var diag = File.ReadAllText(Path.Combine(folder, Packages.Diagnostic));
        Assert.Single(Regex.Matches(batch, "INSERT @Solicitudes"));
        Assert.DoesNotContain("ALTER LOGIN", diag);
        Assert.Contains("ALTER USER", batch);
        Assert.Contains("SID=", batch);
        Assert.Contains("local_tcp_port", batch);
        Assert.DoesNotContain("CREATE USER", batch);
        Assert.True(batch.IndexOf("COMMIT TRANSACTION", StringComparison.Ordinal) < batch.IndexOf("Confirmacion_SQL", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => Packages.Apply(folder, "incorrecta"));
        Assert.Equal(hashes, files.Select(Hash));
        Assert.False(File.Exists(Path.Combine(folder, Packages.Backup)));
        var report = File.ReadAllText(Path.Combine(folder, Packages.Report));
        Assert.DoesNotContain("Ficticia", report);
        Assert.DoesNotContain("Password=", report);
        Assert.DoesNotContain(Code(folder), report);
        Assert.DoesNotContain("Ficticia", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(folder, Packages.Envelope))));
    }

    [Fact]
    public void SimulatedConfirmationOnlyOnTempCopiesSharesPasswordAndResumes()
    {
        var roots = Demo.Create(temp.FullName);
        var files = roots.Select(Config).ToArray();
        var originals = files.Select(File.ReadAllBytes).ToArray();
        var folder = Packages.Prepare(Inventory.Scan(profile, roots), temp.FullName);
        var code = Code(folder);
        Assert.NotEmpty(code);
        Packages.Apply(folder, code);
        var backup = File.ReadAllBytes(Path.Combine(folder, Packages.Backup));
        string Password(string file)
        {
            var text = File.ReadAllText(file);
            Assert.Contains("// Ejemplo", text);
            Assert.Contains("Prueba de conservación", text);
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var sql = new SqlConnectionStringBuilder(json.RootElement.GetProperty("ConnectionStrings").GetProperty("Datos").GetString());
            Assert.Equal(profile.Target, sql.DataSource);
            return sql.Password;
        }
        var pass = Password(files[0]);
        Assert.Equal(36, pass.Length);
        Assert.True(pass == Password(files[1]));
        Assert.Contains(pass, File.ReadAllText(Path.Combine(folder, Packages.Batch)));
        Assert.DoesNotContain(pass, File.ReadAllText(Path.Combine(folder, Packages.Report)));
        Assert.DoesNotContain(pass, File.ReadAllText(Path.Combine(folder, Packages.Diagnostic)));
        Assert.True(File.ReadAllBytes(files[0]).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.False(File.ReadAllBytes(files[1]).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var time = File.GetLastWriteTimeUtc(files[0]);
        File.WriteAllBytes(files[1], originals[1]);
        Packages.Apply(folder, code);
        Assert.Equal(time, File.GetLastWriteTimeUtc(files[0]));
        Assert.True(pass == Password(files[1]));
        Assert.Equal(backup, File.ReadAllBytes(Path.Combine(folder, Packages.Backup)));
        File.WriteAllText(files[0], "externo");
        Assert.Equal("Modificado externamente", Packages.Apply(folder, code)[files[0]]);
        Assert.Equal("externo", File.ReadAllText(files[0]));
    }

    [Fact]
    public void RejectsTamperingAndStalePreview()
    {
        var roots = Demo.Create(temp.FullName);
        var review = Inventory.Scan(profile, roots);
        Assert.Throws<InvalidOperationException>(() => Packages.Prepare(review, roots[0].Folder));
        var folder = Packages.Prepare(review, temp.FullName);
        var envelope = Path.Combine(folder, Packages.Envelope);
        var bytes = File.ReadAllBytes(envelope);
        bytes[^1] ^= 1;
        File.WriteAllBytes(envelope, bytes);
        Assert.ThrowsAny<CryptographicException>(() => Packages.Apply(folder, Code(folder)));
        File.AppendAllText(Config(roots[0]), " ");
        Assert.Throws<InvalidOperationException>(() => Packages.Prepare(review, temp.FullName));
        Assert.Throws<InvalidOperationException>(() => Inventory.Scan(profile with { Machine = "Otro-" + Environment.MachineName }, roots));
    }

    [Theory]
    [InlineData("Server=192.0.2.10;Database=OTRA;uid=DEMO_COMPARTIDO;pwd=x")]
    [InlineData("Server=192.0.2.30;Database=DEMO_DB;uid=demo_compartido;pwd=x")]
    [InlineData("Server=192.0.2.10;Database=DEMO_DB;uid=a;uid=b;pwd=x")]
    [InlineData("Server=192.0.2.10;Database=DEMO_DB;uid=a;pwd=${SECRET}")]
    [InlineData("ENC(abc)")]
    [InlineData("192.0.2.10")]
    public void UnsafeOrSharedReferenceBlocksPreparation(string value)
    {
        var roots = Demo.Create(temp.FullName);
        File.WriteAllText(Config(roots[1]), JsonSerializer.Serialize(new { ConnectionStrings = new { Test = value.Replace("DEMO_DB", LocalProfile.Current.Database) } }));
        Assert.False(Inventory.Scan(profile, roots).CanPrepare);
    }

    [Fact]
    public void PreservesIntegratedAndSkipsNestedBackups()
    {
        var roots = Demo.Create(temp.FullName);
        var backup = Directory.CreateDirectory(Path.Combine(roots[0].Folder, "backup"));
        File.WriteAllText(Path.Combine(backup.FullName, "appsettings.json"), "broken");
        File.WriteAllText(Config(roots[1]), $$"""{"Default":"Server=192.0.2.10;Database={{LocalProfile.Current.Database}};Integrated Security=SSPI"}""");
        var review = Inventory.Scan(profile, roots);
        Assert.True(review.CanPrepare);
        Assert.Equal(2, review.Items.Length);
        Assert.Contains("Integrada", review.Items[1].Result.Status);
    }
}
