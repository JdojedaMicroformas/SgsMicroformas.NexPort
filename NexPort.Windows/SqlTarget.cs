using Microsoft.Data.SqlClient;
using System.Data;

namespace NexPort;

public sealed class SqlTarget
{
    readonly string endpoint;
    internal string Endpoint => endpoint;
    readonly string? login, password;
    readonly bool trustCertificate;
    static string Database => LocalProfile.Current.Database;

    public SqlTarget(string endpoint, string? login = null, string? password = null, bool trustCertificate = false)
    {
        Profile.Endpoint(endpoint);
        this.endpoint = endpoint;
        this.login = login;
        this.password = password;
        this.trustCertificate = trustCertificate;
    }

    SqlConnection Connect(string database, string? user, string? secret)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = endpoint,
            InitialCatalog = database,
            IntegratedSecurity = user == null,
            Pooling = false,
            ConnectRetryCount = 0,
            ConnectTimeout = 8,
            Encrypt = true,
            TrustServerCertificate = trustCertificate,
            ApplicationName = "NexPort",
            PersistSecurityInfo = false
        };
        if (user != null) { builder.UserID = user; builder.Password = secret; }
        var connection = new SqlConnection(builder.ConnectionString);
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    static Instance Inspect(SqlConnection connection, SqlTransaction? tx = null)
    {
        using var cmd = new SqlCommand("""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),CONVERT(nvarchar(64),SERVERPROPERTY('ProductVersion')),
              COALESCE(CONVERT(nvarchar(30),DATABASEPROPERTYEX(@db,'Status')),N'Ausente o no visible'),
              ORIGINAL_LOGIN(), ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DEFINITION'),0),
              ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY LOGIN'),0), ISNULL(HAS_DBACCESS(@db),0),
              CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly'))
            """, connection, tx);
        cmd.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = Database;
        using var r = cmd.ExecuteReader();
        r.Read();
        var result = new Instance(r.GetString(0), r.GetString(1), Database, r.GetString(2), "", r.GetString(3),
            r.GetInt32(4) == 1, r.GetInt32(5) == 1, false, r.GetInt32(7) == 0);
        bool available = r.GetInt32(6) == 1 && result.State == "ONLINE";
        r.Close();
        if (!available) return result;
        if (tx == null) connection.ChangeDatabase(Database);
        using var db = new SqlCommand("""
            SELECT ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','ALTER ANY USER'),0),
                   CONCAT(DB_ID(),N'/',CONVERT(nvarchar(33),create_date,126),N'/',service_broker_guid)
            FROM sys.databases WHERE name=@db AND database_id=DB_ID()
            """, connection, tx);
        db.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = Database;
        using var row = db.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException();
        return result with { AlterUser = row.GetInt32(0) == 1, Identity = row.GetString(1) };
    }

    public Instance Probe()
    {
        using var connection = Connect("master", login, password);
        return Inspect(connection);
    }

    static Account Resolve(SqlConnection connection, SqlTransaction? tx, string name)
    {
        using var cmd = new SqlCommand("""
            DECLARE @Solicitudes TABLE(nombre sysname PRIMARY KEY);
            INSERT @Solicitudes VALUES (@name);
            """ + "\n" + SqlScripts.Resolve, connection, tx);
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidDataException();
        var action = r.GetString(6);
        if ((!r.IsDBNull(1) && !r.GetString(1).Equals(name, StringComparison.OrdinalIgnoreCase)) ||
            (!r.IsDBNull(3) && !r.GetString(3).Equals(name, StringComparison.OrdinalIgnoreCase)))
            action = "Nombre ambiguo";
        return new Account(name, r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(4) ? null : r.GetString(4), action);
    }

    public ConnectedPlan ReviewPlan(Review review, Instance expected)
    {
        if (!expected.Readable || review.Profile.Target != endpoint)
            throw new InvalidOperationException("Verifica la base y VIEW ANY DEFINITION.");
        using var connection = Connect("master", login, password);
        if (Inspect(connection) != expected) throw new InvalidOperationException("Cambió la instancia o sus permisos.");
        return new(review, expected, review.Logins.Select(n => Resolve(connection, null, n)).ToArray());
    }

    // En integración, arma el corte de la respuesta del servidor al COMMIT.
    internal Action? BeforeCommit { get; init; }

    internal void Execute(Instance expected, Account[] accounts, Dictionary<string, string> keys,
        Action recheckFiles, Action committing)
    {
        using var connection = Connect(Database, login, password);
        using var tx = connection.BeginTransaction(IsolationLevel.Serializable);
        if (!expected.Writable || Inspect(connection, tx) != expected)
            throw new InvalidOperationException("Cambió la instancia o los permisos.");
        foreach (var account in accounts)
        {
            if (!account.Allowed || Resolve(connection, tx, account.Name) != account)
                throw new InvalidOperationException("La resolución SQL cambió. Repite la revisión.");
            using var cmd = new SqlCommand("DECLARE @cmd nvarchar(max);\n" + SqlScripts.ApplyOne, connection, tx);
            cmd.Parameters.Add("@n", SqlDbType.NVarChar, 128).Value = account.Name;
            cmd.Parameters.Add("@a", SqlDbType.NVarChar, 100).Value = account.Action;
            cmd.Parameters.Add("@p", SqlDbType.NVarChar, 128).Value = keys[account.Name];
            cmd.Parameters.Add("@sid", SqlDbType.VarBinary, 85).Value = Convert.FromHexString(account.UserSid![2..]);
            cmd.ExecuteNonQuery();
        }
        recheckFiles();
        committing();
        BeforeCommit?.Invoke();
        tx.Commit();
    }

    internal bool TestAccess(Instance expected, Account account, string secret)
    {
        try
        {
            using var connection = Connect(Database, account.Name, secret);
            using var cmd = new SqlCommand("""
                SELECT CASE WHEN DB_NAME()=@db AND ORIGINAL_LOGIN()=@name AND USER_NAME()=@name
                    AND CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))=@server
                    AND SUSER_SID()=@sid AND SUSER_SID()=(SELECT sid FROM sys.database_principals WHERE principal_id=USER_ID())
                    THEN 1 ELSE 0 END
                """, connection);
            cmd.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = Database;
            cmd.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = account.Name;
            cmd.Parameters.Add("@server", SqlDbType.NVarChar, 128).Value = expected.Server;
            cmd.Parameters.Add("@sid", SqlDbType.VarBinary, 85).Value = Convert.FromHexString((account.LoginSid ?? account.UserSid!)[2..]);
            return (int)cmd.ExecuteScalar()! == 1;
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException or IOException) { return false; }
    }
}
