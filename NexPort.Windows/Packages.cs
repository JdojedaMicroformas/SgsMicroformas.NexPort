using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace NexPort;

public static partial class Packages
{
    public static readonly string Envelope = $"Cambios_{LocalProfile.Current.Database}.dpapi", Report = $"Reporte_{LocalProfile.Current.Database}.json",
        Backup = $"Originales_{LocalProfile.Current.Database}.dpapi", Diagnostic = $"01_Diagnostico_{LocalProfile.Current.Database}.sql", Batch = $"02_Aplicar_Logins_{LocalProfile.Current.Database}.sql";
    record Change(string Path, string Before, byte[] Data);
    record Package(int Version, DateTime Created, Review Review, string Code, Change[] Files);
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes($"NexPort.{LocalProfile.Current.Database}.v1");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    static byte[] Seal<T>(T value) => ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), Entropy, DataProtectionScope.CurrentUser);
    static T Open<T>(string path) => JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(
        File.ReadAllBytes(Inventory.Local(path)), Entropy, DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();

    static string Password()
    {
        string[] groups = ["ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz", "0123456789", "!@#$-_"];
        var chars = (string.Concat(groups));
        var result = RandomNumberGenerator.GetString(chars, 36).ToCharArray();
        for (int i = 0; i < groups.Length; i++) result[i] = groups[i][RandomNumberGenerator.GetInt32(groups[i].Length)];
        RandomNumberGenerator.Shuffle(result.AsSpan());
        return new string(result);
    }

    static string PrivateFolder(string parent, Root[] roots)
    {
        var local = Inventory.Local(parent);
        foreach (var root in roots)
        {
            var relative = Path.GetRelativePath(Inventory.Local(root.Folder), local);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\"))
                throw new InvalidOperationException("La salida debe quedar fuera de todas las aplicaciones.");
        }
        var path = Path.Combine(local, $"{LocalProfile.Current.Database}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
        if (!new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected)
            throw new InvalidOperationException("No fue posible restringir el acceso.");
        return path;
    }

    static void SaveReport(string folder, Package package, Dictionary<string, string> statuses, string state)
    {
        var review = package.Review;
        var report = new
        {
            estado = state,
            creadoUtc = package.Created,
            actualizadoUtc = DateTime.UtcNow,
            equipo = review.Profile.Machine,
            origen = review.Profile.Source,
            destino = review.Profile.Target,
            baseDatos = LocalProfile.Current.Database,
            logins = review.Logins,
            archivos = review.Items.Select(i => new
            {
                sitio = i.Root.Site,
                aplicacion = i.Root.App,
                ruta = i.Path,
                sha256Original = i.Hash,
                login = i.Result.Login,
                baseDatos = i.Result.Database,
                estado = i.Result.Status == Review.Ready ? statuses.GetValueOrDefault(i.Path, i.Result.Status) : i.Result.Status
            }),
            pendientes = review.Items.Where(i => i.Result.Status != Review.Ready).Select(i => new { ruta = i.Path, motivo = i.Result.Status })
        };
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(report, Json));
        File.Move(temp, Path.Combine(folder, Report), true);
    }

    static void Check(Review review)
    {
        if (!review.CanPrepare || !Inventory.Scan(review.Profile, review.Roots).Items.SequenceEqual(review.Items))
            throw new InvalidOperationException("Repite la revisión. Hay bloqueos o cambió el inventario.");
    }

    public static string Prepare(Review review, string parent)
    {
        Check(review);
        var passwords = review.Logins.ToDictionary(n => n, _ => Password(), StringComparer.OrdinalIgnoreCase);
        var code = $"{LocalProfile.Current.Database}-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        List<Change> changes = [];
        foreach (var item in review.Items.Where(i => i.Result.Status == Review.Ready).DistinctBy(i => i.Path, StringComparer.OrdinalIgnoreCase))
        {
            var raw = Inventory.Read(item.Path);
            if (Settings.Hash(raw) != item.Hash) throw new InvalidOperationException("Cambió un archivo. Repite la revisión.");
            var next = Settings.Read(raw, review.Profile, passwords).Data;
            if (raw.SequenceEqual(next)) throw new InvalidDataException();
            changes.Add(new(item.Path, item.Hash, next));
        }
        var package = new Package(1, DateTime.UtcNow, review, code, changes.ToArray());
        var encrypted = Seal(package);
        var diagnostic = SqlScripts.Generate(review);
        var batch = SqlScripts.Generate(review, passwords, code);
        Check(review);
        string folder = PrivateFolder(parent, review.Roots);
        File.WriteAllBytes(Path.Combine(folder, Envelope), encrypted);
        File.WriteAllText(Path.Combine(folder, Diagnostic), diagnostic, new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, Batch), batch, new UTF8Encoding(true));
        SaveReport(folder, package, changes.ToDictionary(c => c.Path, _ => "Preparado"), "Pendiente de ejecución en SSMS");
        return folder;
    }

    static Package Load(string folder)
    {
        var package = Open<Package>(Path.Combine(folder, Envelope));
        if (package.Version != 1) throw new InvalidDataException();
        package.Review.Profile.Validate();
        return package;
    }

    public static Review Inspect(string folder) => Load(folder).Review;

    static string State(Change change)
    {
        var hash = Settings.Hash(Inventory.Read(change.Path));
        return hash == change.Before ? "Pendiente" : hash == Settings.Hash(change.Data) ? "Aplicado" : "Modificado externamente";
    }

    public static IReadOnlyDictionary<string, string> Apply(string folder, string code)
    {
        var package = Load(folder);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code.Trim()), Encoding.UTF8.GetBytes(package.Code)))
            throw new InvalidOperationException("Confirmacion_SQL incorrecta. No se aplicaron cambios.");

        var states = package.Files.ToDictionary(c => c.Path, State);
        if (states.ContainsValue("Modificado externamente"))
        {
            SaveReport(folder, package, states, "Detenido por cambios externos");
            return states;
        }
        EnsureBackup(package.Files, folder, states);
        try
        {
            foreach (var change in package.Files)
            {
                states[change.Path] = State(change);
                if (states[change.Path] == "Aplicado") continue;
                if (states[change.Path] != "Pendiente") break;
                states[change.Path] = Publish(change);
                if (states[change.Path] != "Aplicado") break;
                SaveReport(folder, package, states, "En curso");
            }
        }
        finally
        {
            SaveReport(folder, package, states, states.Values.All(s => s == "Aplicado")
                ? "Archivos aplicados. Acceso SQL sin verificar" : "Interrumpido. Revise los archivos antes de retomar");
        }
        return states;
    }

    static void EnsureBackup(Change[] files, string folder, Dictionary<string,string> states)
    {
        var backup = Path.Combine(folder, Backup);
        if (!File.Exists(backup))
        {
            if (states.ContainsValue("Aplicado")) throw new InvalidOperationException("Falta el respaldo original.");
            var originals = files.ToDictionary(c => c.Path, c => Inventory.Read(c.Path));
            var temp = Path.Combine(folder, Path.GetRandomFileName());
            File.WriteAllBytes(temp, Seal(originals));
            File.Move(temp, backup);
        }
        var saved = Open<Dictionary<string, byte[]>>(backup);
        if (files.Any(c => !saved.ContainsKey(c.Path) || Settings.Hash(saved[c.Path]) != c.Before))
            throw new InvalidOperationException("El respaldo no corresponde a los originales.");
    }

    static string Publish(Change change)
    {
        var state = State(change);
        if (state != "Pendiente") return state;
        var temp = Path.Combine(Path.GetDirectoryName(change.Path)!, Path.GetRandomFileName());
        var file = new FileInfo(change.Path);
        var security = file.GetAccessControl();
        security.SetAccessRuleProtection(true, true);
        try
        {
            using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.WriteThrough, security))
                stream.Write(change.Data);
            state = State(change);
            if (state != "Pendiente") return state;
            File.Replace(temp, change.Path, null);
            return State(change);
        }
        finally { File.Delete(temp); }
    }
}
