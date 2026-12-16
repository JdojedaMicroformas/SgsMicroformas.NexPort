using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace NexPort.Tests;

public class Sql2017Tests(ITestOutputHelper output)
{
    sealed class DockerFactAttribute : FactAttribute
    {
        public DockerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("NEXPORT_SQL2017_TEST") != "1")
                Skip = "Requiere Docker y aceptación explícita de la licencia Developer.";
        }
    }

    static string Docker(string args, string? key = null)
    {
        var start = new ProcessStartInfo("docker", args) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        if (key != null) start.Environment["MSSQL_SA_PASSWORD"] = key;
        using var p = Process.Start(start)!;
        var data = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("Docker no pudo completar la operación de prueba.");
        return data;
    }

    // Solo reenvía tráfico TLS de la instancia desechable por loopback.
    // Al armarse se descarta la siguiente respuesta del servidor y se cierra el canal.
    sealed class CommitCut : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        int armed;
        public bool Dropped { get; private set; }
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public int Start(int port)
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await listener.AcceptTcpClientAsync();
                        _ = Relay(client, port);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            });
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        async Task Relay(TcpClient client, int port)
        {
            using (client)
            using (var server = new TcpClient())
            {
                try
                {
                    await server.ConnectAsync(IPAddress.Loopback, port);
                    var a = client.GetStream();
                    var b = server.GetStream();
                    async Task Replies()
                    {
                        byte[] buffer = new byte[16384];
                        int n;
                        while ((n = await b.ReadAsync(buffer)) > 0)
                        {
                            if (Interlocked.Exchange(ref armed, 0) == 1) { Dropped = true; return; }
                            await a.WriteAsync(buffer.AsMemory(0, n));
                        }
                    }
                    await Task.WhenAny(a.CopyToAsync(b), Replies());
                }
                catch (IOException) { }
                catch (SocketException) { }
            }
        }
        public void Dispose() => listener.Stop();
    }

    static Task CheckPreview(Review inventory, string secret)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var window = new SqlWindow(inventory.Profile, inventory.Roots) { ShowInTaskbar = false, Opacity = 0 };
                window.Shown += async (_, _) =>
                {
                    try
                    {
                        var body = window.Controls[0];
                        var controls = body.Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.Cast<Control>()).ToArray();
                        var auth = controls.OfType<CheckBox>().ToArray();
                        Assert.True(auth[0].Checked);
                        auth[0].Checked = false;
                        auth[1].Checked = true;
                        var fields = controls.OfType<TextBox>().ToArray();
                        fields[0].Text = "sa";
                        fields[1].Text = secret;
                        Assert.True(fields[1].UseSystemPasswordChar);
                        var buttons = controls.OfType<Button>().ToArray();
                        buttons[0].PerformClick();
                        while (!body.Enabled) await Task.Delay(30);
                        Assert.True(buttons[1].Enabled);
                        buttons[1].PerformClick();
                        while (!body.Enabled) await Task.Delay(30);
                        var grid = body.Controls.OfType<DataGridView>().Single();
                        Assert.Equal(5, grid.Rows.Count);
                        Assert.False(buttons[2].Enabled);
                        grid.Rows[0].Cells[0].Value = true;
                        Assert.True(buttons[2].Enabled);
                        fields[1].Clear();
                        Assert.False(buttons[2].Enabled);
                    }
                    catch (Exception e) { finished.TrySetException(e); }
                    finally { window.Close(); }
                };
                Application.Run(window);
                finished.TrySetResult();
            }
            catch (Exception e) { finished.TrySetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    [DockerFact]
    public async Task RestoredUsersAndLostCommitOnIsolatedSql2017()
    {
        var folder = Directory.CreateTempSubdirectory("NexPort2017-");
        string key = "Np!7" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "z";
        var name = "nexport-" + Guid.NewGuid().ToString("N");
        var db = LocalProfile.Current.Database;
        Docker($"run --rm -d --name {name} -e ACCEPT_EULA=Y -e MSSQL_PID=Developer -e MSSQL_SA_PASSWORD -p 127.0.0.1::1433 mcr.microsoft.com/mssql/server:2017-latest", key);
        try
        {
            var port = int.Parse(Docker($"port {name} 1433/tcp").Split(':').Last());
            using var proxy = new CommitCut();
            var endpoint = $"127.0.0.1,{proxy.Start(port)}";
            var sa = new SqlConnectionStringBuilder
            {
                DataSource = endpoint,
                UserID = "sa",
                Password = key,
                TrustServerCertificate = true,
                Encrypt = true,
                Pooling = false,
                ConnectTimeout = 3,
                InitialCatalog = "master"
            };
            using var connection = new SqlConnection(sa.ConnectionString);
            for (int attempt = 0; ; attempt++)
            {
                try { connection.Open(); break; }
                catch (SqlException) when (attempt < 35) { Thread.Sleep(1000); }
            }
            Assert.StartsWith("14.", connection.ServerVersion);
            output.WriteLine("SQL Server " + connection.ServerVersion);
            void Execute(string sql)
            {
                using var cmd = new SqlCommand(sql, connection);
                cmd.ExecuteNonQuery();
            }
            string Sid(string sql)
            {
                using var cmd = new SqlCommand(sql, connection);
                return Convert.ToHexString((byte[])cmd.ExecuteScalar()!);
            }
            Execute($"CREATE DATABASE [{db}]");
            connection.ChangeDatabase(db);
            var names = new[] { "np_missing", "np_orphan", "np_matched", "np_cut", "np_unchanged" };
            foreach (var n in names.Append("np_limited"))
            {
                Execute($"CREATE LOGIN [{n}] WITH PASSWORD='{key}', CHECK_POLICY=ON; CREATE USER [{n}] FOR LOGIN [{n}]");
            }
            var originalSid = Sid("SELECT sid FROM sys.database_principals WHERE name=N'np_missing'");
            connection.ChangeDatabase("master");
            Execute($"BACKUP DATABASE [{db}] TO DISK=N'/var/opt/mssql/data/nexport.bak' WITH COPY_ONLY");
            Execute("DROP LOGIN np_missing; DROP LOGIN np_orphan;");
            Execute($"CREATE LOGIN np_orphan WITH PASSWORD='{key}';");
            Execute($"RESTORE DATABASE [{db}] FROM DISK=N'/var/opt/mssql/data/nexport.bak' WITH REPLACE");
            Execute("GRANT VIEW ANY DEFINITION TO [np_limited]");
            connection.ChangeDatabase(db);
            var sql = new SqlTarget(endpoint, "sa", key, true);
            var root = Directory.CreateDirectory(Path.Combine(folder.FullName, "web"));
            var root2 = Directory.CreateDirectory(Path.Combine(folder.FullName, "other"));
            var file = Path.Combine(root.FullName, "appsettings.json");
            var file2 = Path.Combine(root2.FullName, "appsettings.json");
            string Config(IEnumerable<string> users) => JsonSerializer.Serialize(new
            {
                ConnectionStrings = users.ToDictionary(n => n,
                n => $"Server=192.0.2.10;Database={db};User Id={n};Password=Old_demo_9;Encrypt=True;TrustServerCertificate=True")
            });
            File.WriteAllText(file, Config(names));
            File.WriteAllText(file2, Config(["np_missing"]));
            var profile = new Profile(Environment.MachineName, "192.0.2.10", endpoint);
            Review Scan() => Inventory.Scan(profile, [new Root("Demo", "A", root.FullName), new Root("Demo", "B", root2.FullName)]);
            var review = Scan();
            var before = File.ReadAllBytes(file);
            var secondBefore = File.ReadAllBytes(file2);
            var sidBefore = Sid("SELECT sid FROM sys.database_principals WHERE name=N'np_orphan'");
            var credentialsBefore = Sid("SELECT password_hash FROM sys.sql_logins WHERE name=N'np_matched'");
            await CheckPreview(review, key);
            output.WriteLine("WinForms: conexión y revisión de cinco logins, selección e invalidación de credenciales.");
            var limited = new SqlTarget(endpoint, "np_limited", key, true);
            var perms = limited.Probe();
            Assert.False(perms.Writable);
            var denied = limited.ReviewPlan(review, perms);
            Assert.Throws<InvalidOperationException>(() => Packages.Rotate(limited, denied, ["np_missing"], folder.FullName));
            output.WriteLine("Permisos insuficientes: bloqueado sin modificar SQL ni archivos.");
            var instance = sql.Probe();
            Assert.True(instance.Writable);
            var plan = sql.ReviewPlan(review, instance);
            Account Find(string n) => plan.Accounts.Single(a => a.Name == n);
            Assert.Equal("Crear con SID", Find("np_missing").Action);
            Assert.Equal("Vincular y rotar", Find("np_orphan").Action);
            Assert.Equal("Rotar", Find("np_matched").Action);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(secondBefore, File.ReadAllBytes(file2));
            Assert.Equal(sidBefore, Sid("SELECT sid FROM sys.database_principals WHERE name=N'np_orphan'"));
            Assert.True(credentialsBefore == Sid("SELECT password_hash FROM sys.sql_logins WHERE name=N'np_matched'"));
            string UserSid(string n) => Sid($"SELECT sid FROM sys.database_principals WHERE name=N'{n}'");
            string LoginSid(string n) => Sid($"SELECT sid FROM sys.server_principals WHERE name=N'{n}'");
            var restored = UserSid("np_missing");
            Assert.Equal(originalSid, restored);
            var orphan = LoginSid("np_orphan");
            var linked = LoginSid("np_matched");
            File.AppendAllText(file, " ");
            Assert.Throws<InvalidOperationException>(() => Packages.Rotate(sql, plan, ["np_missing"], folder.FullName));
            File.WriteAllBytes(file, before);
            Execute("ALTER LOGIN np_orphan DISABLE");
            var rejected = Packages.Rotate(sql, plan, names.Take(3).ToArray(), folder.FullName);
            Assert.StartsWith("Sin COMMIT", rejected.Sql);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal("Crear con SID", sql.ReviewPlan(review, instance).Accounts.Single(a => a.Name == "np_missing").Action);
            Execute("ALTER LOGIN np_orphan ENABLE");
            output.WriteLine("Plan obsoleto: reversión SQL comprobada, sin publicación de archivos.");
            var result = Packages.Rotate(sql, plan, names.Take(3).ToArray(), folder.FullName);
            output.WriteLine("SQL " + result.Sql + " / " + string.Join(", ", result.Access.Values));
            Assert.True(result.Complete);
            Assert.Equal(restored, LoginSid("np_missing"));
            Assert.Equal(orphan, UserSid("np_orphan"));
            Assert.Equal(linked, LoginSid("np_matched"));
            Assert.NotEqual(sidBefore, UserSid("np_orphan"));
            Assert.True(credentialsBefore != Sid("SELECT password_hash FROM sys.sql_logins WHERE name=N'np_matched'"));
            Assert.True(File.Exists(Path.Combine(result.Folder, Packages.Backup)));
            string Secret(string path, string user)
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                return new SqlConnectionStringBuilder(doc.RootElement.GetProperty("ConnectionStrings").GetProperty(user).GetString()).Password;
            }
            Assert.True(Secret(file, "np_missing") == Secret(file2, "np_missing"));
            Assert.True(Secret(file, "np_unchanged") == "Old_demo_9");
            var report = File.ReadAllText(Path.Combine(result.Folder, Packages.OnlineReport));
            foreach (var secret in names.Take(3).Select(n => Secret(file, n)).Append(key))
                Assert.True(report.IndexOf(secret, StringComparison.Ordinal) < 0);
            Assert.DoesNotContain("Password=", report);
            output.WriteLine("SID restaurado conservado, huérfano vinculado y login existente rotado. Dos archivos y selección parcial verificados.");

            var cut = new SqlTarget(endpoint, "sa", key, true) { BeforeCommit = proxy.Arm };
            var second = cut.ReviewPlan(Scan(), instance);
            var original = File.ReadAllBytes(file);
            var uncertain = Packages.Rotate(cut, second, ["np_cut"], folder.FullName);
            Assert.True(proxy.Dropped);
            Assert.Contains("Indeterminado", uncertain.Sql);
            Assert.Contains("Indeterminado", File.ReadAllText(Path.Combine(uncertain.Folder, Packages.OnlineReport)));
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.Throws<InvalidOperationException>(() => Packages.Rotate(sql, second, ["np_cut"], folder.FullName));
            Execute("ALTER LOGIN np_cut DISABLE");
            var unresolved = Packages.Resume(sql, instance);
            Assert.Equal("No verificado", unresolved.Access["np_cut"]);
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.NotNull(Packages.Pending(instance));
            Execute("ALTER LOGIN np_cut ENABLE");
            File.AppendAllText(file, " ");
            var conflict = Packages.Resume(sql, instance);
            Assert.Equal("Modificado externamente", conflict.Files[file]);
            Assert.Equal(original.Length + 1, new FileInfo(file).Length);
            File.WriteAllBytes(file, original);
            var resumed = Packages.Resume(sql, instance);
            Assert.True(resumed.Complete);
            Assert.Null(Packages.Pending(instance));
            output.WriteLine("Se descartó la respuesta real de COMMIT. " + resumed.Sql + ". Reanudación sin segundo DDL.");
        }
        finally
        {
            Docker($"rm -f {name}");
            folder.Delete(true);
        }
    }
}
