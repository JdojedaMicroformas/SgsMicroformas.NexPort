using NexPort;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        try { Application.Run(new MainWindow()); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Revisa el formato y los permisos de NexPort.local.json.", "NexPort");
        }
    }
}

public class MainWindow : Form
{
    static readonly Color Ink = Color.FromArgb(25, 44, 65), Orange = Color.FromArgb(232, 117, 22);
    readonly TextBox machine = new() { Text = Environment.MachineName }, source = new() { Text = LocalProfile.Current.Source },
        target = new() { Text = LocalProfile.Current.Target };
    readonly Label summary = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft },
        status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        BackgroundColor = Color.White,
        BorderStyle = BorderStyle.None,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        EnableHeadersVisualStyles = false,
        ColumnHeadersHeight = 38,
        RowTemplate = { Height = 36 },
        ColumnHeadersDefaultCellStyle = new() { BackColor = Ink, ForeColor = Color.White },
        AlternatingRowsDefaultCellStyle = new() { BackColor = Color.FromArgb(244, 247, 250) }
    };
    readonly Button prepare;
    readonly List<Root> roots = [];
    Review? review;
    string? last;
    bool demo;

    void ExitDemo()
    {
        if (!demo) return;
        roots.Clear();
        demo = false;
        source.Text = LocalProfile.Current.Source;
        target.Text = LocalProfile.Current.Target;
    }

    static Button ActionButton(string caption, Func<Task> handler, bool primary = false)
    {
        var button = new Button
        {
            Text = caption,
            AutoSize = true,
            Height = 38,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Orange : Color.White,
            ForeColor = Ink,
            Padding = new Padding(8, 3, 8, 3),
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderColor = Color.LightGray;
        button.Click += async (_, _) => await handler();
        return button;
    }

    async Task Run(Func<Task> task)
    {
        try { Enabled = false; UseWaitCursor = true; await task(); }
        catch (Exception e)
        {
            var reason = e is InvalidOperationException ? e.Message :
                "Revisa los permisos, las rutas y la integridad del paquete. Usa la misma cuenta de Windows.";
            status.Text = "Operación detenida. " + reason;
            MessageBox.Show(this, reason, "NexPort", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { Enabled = true; UseWaitCursor = false; }
    }

    public MainWindow()
    {
        Text = "NexPort   •   Microformas";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(244, 247, 250);
        ForeColor = Ink;
        MinimumSize = new Size(1030, 650);
        Size = new Size(1260, 760);
        StartPosition = FormStartPosition.CenterScreen;
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(20, 12, 20, 15) };
        Controls.Add(panel);
        foreach (int h in new[] { 66, 72, 54, 44, 0, 58, 56 })
            panel.RowStyles.Add(new RowStyle(h == 0 ? SizeType.Percent : SizeType.Absolute, h == 0 ? 100 : h));
        panel.Controls.Add(new Label
        {
            Text = $"   NexPort    /    {LocalProfile.Current.Database}      •      Migración de conexiones SQL",
            Font = new Font("Segoe UI Semibold", 16),
            BackColor = Ink,
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleLeft,
            Dock = DockStyle.Fill
        });
        var inputs = new TableLayoutPanel { ColumnCount = 3, RowCount = 2, Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
        foreach (var title in new[] { "Equipo esperado  ·  Actual " + Environment.MachineName, "Servidor de origen", $"Destino SQL  ·  {LocalProfile.Current.Database}" })
        {
            inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            inputs.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill, AutoSize = true });
        }
        foreach (var field in new[] { machine, source, target })
        {
            field.Dock = DockStyle.Fill;
            field.TextChanged += (_, _) => ResetReview();
            inputs.Controls.Add(field);
        }
        panel.Controls.Add(inputs);
        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill };
        tools.Controls.AddRange([
            ActionButton("Inventariar IIS",()=>Run(async ()=>{
                Root[] found;
                try { found=await Task.Run(Inventory.Iis); }
                catch { throw new InvalidOperationException("No se pudo leer IIS. Comprueba instalación y permisos. Puedes agregar rutas manualmente."); }
                ExitDemo();
                foreach(var entry in found) if(!roots.Contains(entry)) roots.Add(entry);
                ResetReview();
            })),
            ActionButton("+ Agregar ruta",()=>Run(()=>{
                var path=Pick("Carpeta de aplicación o servicio Windows");
                if(path!=null)
                {
                    ExitDemo();
                    var root=new Root("Manual",Path.GetFileName(path),path);
                    if(!roots.Contains(root)) roots.Add(root);
                    ResetReview();
                }
                return Task.CompletedTask;
            })),
            ActionButton("Limpiar",()=>{roots.Clear();ExitDemo();ResetReview();return Task.CompletedTask;}),
            ActionButton("Datos ficticios",()=>Run(async ()=>{
                roots.Clear();
                roots.AddRange(Demo.Create(DemoDirectory()));
                demo=true;
                machine.Text=Environment.MachineName;
                source.Text="192.0.2.10";
                target.Text="192.0.2.20,1433";
                await Preview();
            })),
            ActionButton("1   Revisar",()=>Run(Preview),true)
        ]);
        panel.Controls.Add(tools);
        summary.Font = new Font(Font, FontStyle.Bold);
        panel.Controls.Add(summary);
        foreach (var name in new[] { "Sitio", "Aplicación", "Ruta física", "Archivo", "Servidor", "Base", "Login", "Tratamiento" })
        {
            int index = grid.Columns.Add(name, name);
            grid.Columns[index].FillWeight = index is 2 or 7 ? 170 : 100;
        }
        panel.Controls.Add(grid);
        panel.Controls.Add(status);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill };
        prepare = ActionButton("2   Preparar paquete", () => Run(Prepare), true);
        bottom.Controls.AddRange([prepare, ActionButton("Aplicar o retomar paquete…", () => Run(Apply)),
            ActionButton("Conexión y rotación SQL…", () =>
            {
                try
                {
                    var profile = new Profile(machine.Text.Trim(), source.Text.Trim(), target.Text.Trim());
                    profile.Validate();
                    using var window = new SqlWindow(profile, roots.ToArray());
                    window.ShowDialog(this);
                    if (window.Executed) ResetReview();
                }
                catch (InvalidOperationException ex) { status.Text = ex.Message; }
                return Task.CompletedTask;
            }, true)]);
        panel.Controls.Add(bottom);
        ResetReview();
    }

    string? Pick(string title)
    {
        using var dialog = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, InitialDirectory = last ?? "" };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    void ResetReview()
    {
        review = null;
        prepare.Enabled = false;
        grid.Rows.Clear();
        foreach (var r in roots) grid.Rows.Add(r.Site, r.App, r.Folder);
        summary.Text = $"{roots.Count} rutas   •   Solo se revisan archivos appsettings*.json directamente en cada carpeta";
        status.Text = "Incluye todas las aplicaciones que compartan cuentas. También puedes probar con datos ficticios.";
    }

    async Task Preview()
    {
        ResetReview();
        if (roots.Count == 0) throw new InvalidOperationException("Agrega una carpeta o carga el inventario de IIS.");
        var profile = new Profile(machine.Text.Trim(), source.Text.Trim(), target.Text.Trim());
        var selected = roots.ToArray();
        review = await Task.Run(() => Inventory.Scan(profile, selected));
        grid.Rows.Clear();
        foreach (var item in review.Items)
        {
            var r = item.Result;
            int row = grid.Rows.Add(item.Root.Site, item.Root.App, item.Root.Folder, Path.GetFileName(item.Path), r.Server, r.Database, r.Login, r.Status);
            if (r.Block) grid.Rows[row].DefaultCellStyle.BackColor = Color.MistyRose;
        }
        int blocks = review.Items.Count(i => i.Result.Block);
        summary.Text = (demo ? "DEMO    •    " : "") + $"{review.Items.Where(i => i.Path != "").Select(i => i.Path).Distinct().Count()} archivos    /    {review.Logins.Length} logins a preparar    /    {blocks} bloqueos";
        prepare.Enabled = review.CanPrepare;
        status.Text = review.CanPrepare ? "Vista previa lista. El paquete tendrá una contraseña por login. Los originales permanecerán intactos."
            : "Sin cambios autorizables. Revisa las referencias marcadas, el origen y las rutas.";
    }

    protected virtual string DemoDirectory() => Directory.CreateTempSubdirectory("NexPort-Demo-").FullName;
    protected virtual string? OutputDirectory() => Pick("Selecciona una carpeta local fuera de las aplicaciones. Se creará una subcarpeta privada.");
    protected virtual bool Authorize(Review plan) =>
        MessageBox.Show(this, $"Destino {plan.Profile.Target} / {LocalProfile.Current.Database}\nLogins: {string.Join(", ", plan.Logins)}\n\nEl lote 02 contiene contraseñas. No lo compartas ni lo subas a Git. ¿Preparar sin aplicar?",
            "Autorizar preparación", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    async Task Prepare()
    {
        if (review is not { } plan) return;
        var parent = OutputDirectory();
        if (parent == null || !Authorize(plan)) return;
        last = await Task.Run(() => Packages.Prepare(plan, parent));
        prepare.Enabled = false;
        var files = plan.Items.Where(i => i.Hash != "").DistinctBy(i => i.Path).ToArray();
        var results = await Task.Run(() => files.Select(i => new { i.Path, Before = i.Hash, After = Settings.Hash(File.ReadAllBytes(i.Path)) }).ToArray());
        bool same = results.All(i => i.Before == i.After);
        status.Text = same ? $"{files.Length} originales intactos (SHA-256)   •   {last}" : "Se detectaron cambios externos. Descarta el paquete.";
        ShowResult(status.Text + "\r\n\r\n" + string.Join("\r\n\r\n", results.Select(r =>
            $"{r.Path}\r\nAntes     {r.Before}\r\nDespués   {r.After}")));
    }

    protected virtual void ShowResult(string message)
    {
        using var result = new Form { Text = "Resultado de la preparación", Size = new Size(830, 420), StartPosition = FormStartPosition.CenterParent };
        result.Controls.Add(new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 10),
            Text = message +
            "\r\n\r\nEl lote 02 es secreto. La preparación no ejecutó SQL. Conserva el paquete bajo esta cuenta de Windows."
        });
        result.ShowDialog(this);
    }

    async Task Apply()
    {
        var folder = Pick($"Selecciona la carpeta que contiene {Packages.Envelope}");
        if (folder == null) return;
        var plan = Packages.Inspect(folder);
        using var dialog = new Form { Text = "Confirmación del operador", Size = new Size(700, 450), StartPosition = FormStartPosition.CenterParent };
        var code = new TextBox { Dock = DockStyle.Top, PlaceholderText = "Pega Confirmacion_SQL de SSMS", UseSystemPasswordChar = true };
        var ok = new Button { Text = "Respaldar y aplicar archivos", Dock = DockStyle.Bottom, Height = 44, Enabled = false, DialogResult = DialogResult.OK };
        code.TextChanged += (_, _) => ok.Enabled = code.Text.Trim().Length > 0;
        var text = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = $"{plan.Profile.Machine}   →   {plan.Profile.Target} / {LocalProfile.Current.Database}\r\n\r\nSolo después de confirmar el lote 02 en SSMS. Este valor no verifica acceso a SQL. Se reemplazarán los archivos pendientes.\r\n\r\n" +
            string.Join("\r\n", plan.Items.Where(i => i.Result.Status == Review.Ready).Select(i => i.Path + "   •   " + i.Result.Login))
        };
        dialog.Controls.AddRange([text, code, ok]);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var value = code.Text;
        ResetReview();
        var states = await Task.Run(() => Packages.Apply(folder, value));
        status.Text = $"{states.Values.Count(v => v == "Aplicado")} de {states.Count} aplicados. Acceso SQL sin verificar. Consulta el reporte.";
        MessageBox.Show(this, string.Join("\n", states.Select(s => s.Value + "   " + s.Key)), "Estado por archivo");
    }
}
