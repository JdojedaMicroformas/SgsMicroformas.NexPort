using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NexPort.Tests")]

namespace NexPort;

public sealed record Outcome(string Folder, string Sql, Dictionary<string, string> Access, Dictionary<string, string> Files)
{
    public bool Complete => Files.Count > 0 && Files.Values.All(s => s == "Aplicado") && Access.Values.All(s => s == "Verificado");
}

public static partial class Packages
{
    public const string OnlineReport = "Resultado_SQL.json";
    const string Journal = "Operacion.dpapi";
    const string Unknown = "Indeterminado al confirmar";
    const string Confirmed = "Confirmado";

    sealed record Operation(DateTime Created, Profile Profile, Instance Server, Account[] Accounts,
        Change[] Files, Dictionary<string, string> Keys, string Sql);

    static string PendingPath(Instance server)
    {
        string key = Settings.Hash(Encoding.UTF8.GetBytes($"{server.Server}/{server.Database}".ToUpperInvariant()));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NexPort", "Pendientes", key + ".dpapi");
    }

    public static string? Pending(Instance instance)
    {
        var path = PendingPath(instance);
        return File.Exists(path) ? Open<string>(path) : null;
    }

    // Las marcas de confirmación se persisten antes de entregar el control a SqlClient.
    static void Atomic(string path, byte[] data, bool replace = true)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(data);
            output.Flush(true);
        }
        File.Move(temp, path, replace);
    }

    static void Record(Operation op, Outcome result)
    {
        var report = new
        {
            creadoUtc = op.Created,
            actualizadoUtc = DateTime.UtcNow,
            equipo = op.Profile.Machine,
            instancia = op.Server.Server,
            version = op.Server.Version,
            baseDatos = op.Server.Database,
            sql = result.Sql,
            cuentas = op.Accounts.Select(a => new { login = a.Name, accion = a.Action, sql = result.Sql, acceso = result.Access[a.Name] }),
            archivos = result.Files.Select(f => new { ruta = f.Key, estado = f.Value })
        };
        Atomic(Path.Combine(result.Folder, OnlineReport), JsonSerializer.SerializeToUtf8Bytes(report, Json));
    }

    static Outcome Initial(Operation op, string folder) => new(folder, op.Sql,
        op.Accounts.ToDictionary(a => a.Name, _ => "Sin probar"),
        op.Files.ToDictionary(c => c.Path, _ => "Pendiente"));

    public static Outcome Rotate(SqlTarget sql, ConnectedPlan plan, string[] selected, string parent)
    {
        var accounts = plan.Select(selected);
        var review = plan.Inventory;
        Check(review);
        if (sql.Endpoint != review.Profile.Target || Pending(plan.Instance) != null)
            throw new InvalidOperationException("Verifica el destino y las operaciones pendientes.");
        var keys = accounts.ToDictionary(a => a.Name, _ => Password(), StringComparer.OrdinalIgnoreCase);
        List<Change> changes = [];
        foreach (var path in accounts.SelectMany(a => plan.Paths(a.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var data = Inventory.Read(path);
            var hash = Settings.Hash(data);
            if (review.Items.First(i => i.Path == path).Hash != hash) throw new InvalidDataException();
            var updated = Settings.Read(data, review.Profile, keys).Data;
            if (data.SequenceEqual(updated)) throw new InvalidDataException();
            changes.Add(new(path, hash, updated));
        }
        var folder = PrivateFolder(parent, review.Roots);
        var op = new Operation(DateTime.UtcNow, review.Profile, plan.Instance, accounts, changes.ToArray(), keys, "Sin ejecutar");
        var result = Initial(op, folder);
        EnsureBackup(op.Files, folder, result.Files);
        Record(op, result);
        var marker = PendingPath(op.Server);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using var lease = File.Open(Path.Combine(folder, "Operacion.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var journal = Path.Combine(folder, Journal);
        bool committing = false;
        try
        {
            sql.Execute(plan.Instance, accounts, keys, () => Check(review), () =>
            {
                var pending = op with { Sql = Unknown };
                Atomic(journal, Seal(pending));
                Record(pending, result with { Sql = Unknown });
                Atomic(marker, Seal(folder), false);
                committing = true;
            });
        }
        catch (Exception e) when (!committing)
        {
            var reason = e is SqlException se ? $"Error SQL {se.Number}" : "Cambió el plan o falló la preparación";
            result = result with { Sql = $"Sin COMMIT. {reason}" };
            Record(op, result);
            return result;
        }
        catch
        {
            // Nunca asumir una reversión cuando se perdió la respuesta a COMMIT.
            var unknown = result with { Sql = Unknown };
            Record(op, unknown);
            return unknown;
        }
        op = op with { Sql = Confirmed };
        Record(op, result with { Sql = Confirmed });
        Atomic(journal, Seal(op));
        return VerifyAndPublish(sql, op, folder);
    }

    public static Outcome Resume(SqlTarget sql, Instance instance)
    {
        var folder = Pending(instance) ?? throw new InvalidOperationException("No hay operación pendiente para esta instancia.");
        Inventory.Local(folder);
        using var lease = File.Open(Path.Combine(folder, "Operacion.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var op = Open<Operation>(Path.Combine(folder, Journal));
        op.Profile.Validate();
        if (op.Server != instance || sql.Endpoint != op.Profile.Target || Pending(instance) != folder)
            throw new InvalidOperationException("La operación corresponde a otro destino, perfil u operador.");
        return VerifyAndPublish(sql, op, folder);
    }

    static Outcome VerifyAndPublish(SqlTarget sql, Operation op, string folder)
    {
        var result = Initial(op, folder);
        try
        {
            foreach (var change in op.Files) result.Files[change.Path] = State(change);
            if (sql.Probe() != op.Server) throw new InvalidOperationException("La instancia cambió.");
            foreach (var account in op.Accounts)
            {
                var valid = sql.TestAccess(op.Server, account, op.Keys[account.Name]);
                result.Access[account.Name] = valid ? "Verificado" : "No verificado";
                Record(op, result);
            }
            if (result.Access.Values.Any(s => s != "Verificado")) return result;
            if (op.Sql == Unknown)
                result = result with { Sql = "Indeterminado al confirmar. Cambio verificado por acceso nuevo y SID" };
            foreach (var change in op.Files) result.Files[change.Path] = State(change);
            if (result.Files.ContainsValue("Modificado externamente")) return result;
            if (!File.Exists(Path.Combine(folder, Backup))) throw new InvalidDataException();
            EnsureBackup(op.Files, folder, result.Files);
            foreach (var change in op.Files)
            {
                result.Files[change.Path] = "Error al publicar";
                result.Files[change.Path] = Publish(change);
                Record(op, result);
                if (result.Files[change.Path] != "Aplicado") break;
            }
        }
        catch (Exception ex) when (ex is SqlException or IOException or UnauthorizedAccessException
            or InvalidOperationException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            foreach (var change in op.Files)
            {
                try { result.Files[change.Path] = State(change); }
                catch { result.Files[change.Path] = "No verificable"; }
            }
        }
        finally { Record(op, result); }
        if (result.Complete) File.Delete(PendingPath(op.Server));
        return result;
    }
}
