using Microsoft.Data.SqlClient;
using NexPort;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NexPort.Tests")]

internal sealed class SqlWindow : Form
{
    readonly Profile profile;
    readonly Root[] roots;
    readonly CheckBox windows = new() { Text = "Cuenta Windows", Checked = true, AutoSize = true };
    readonly CheckBox trust = new() { Text = "Confiar en certificado de prueba (sin validar identidad)", AutoSize = true };
    readonly TextBox login = new() { PlaceholderText = "Login SQL", Width = 165, Enabled = false };
    readonly TextBox password = new() { PlaceholderText = "Contraseña", UseSystemPasswordChar = true, Width = 175, Enabled = false };
    readonly Label info = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    readonly TextBox status = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White };
    readonly Button probe = ActionButton("1   Probar conexión");
    readonly Button review = ActionButton("2   Revisar plan");
    readonly Button apply = ActionButton("3   Aplicar cambios");
    readonly Button resume = ActionButton("Verificar y retomar");
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill,
        RowHeadersVisible = false,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        BackgroundColor = Color.White,
        BorderStyle = BorderStyle.None,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        DefaultCellStyle = { WrapMode = DataGridViewTriState.True, Padding = new Padding(4) },
        ColumnHeadersDefaultCellStyle = { ForeColor = Color.White, BackColor = Color.FromArgb(25, 44, 65) },
        EnableHeadersVisualStyles = false,
        ColumnHeadersHeight = 36
    };
    Instance? instance;
    ConnectedPlan? plan;
    bool busy;
    public bool Executed { get; private set; }

    static Button ActionButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        FlatStyle = FlatStyle.Flat,
        BackColor = Color.White,
        Padding = new Padding(7, 4, 7, 4),
        Cursor = Cursors.Hand
    };

    public SqlWindow(Profile profile, Root[] roots)
    {
        this.profile = profile;
        this.roots = roots;
        Text = "NexPort    /    Rotación con conexión SQL";
        Font = new Font("Segoe UI", 10);
        MinimumSize = new Size(1000, 640);
        Size = new Size(1180, 720);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(244, 247, 250);
        ForeColor = Color.FromArgb(25, 44, 65);
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(16) };
        Controls.Add(body);
        foreach (int h in new[] { 52, 75, 73, 0, 58, 108 })
            body.RowStyles.Add(new RowStyle(h == 0 ? SizeType.Percent : SizeType.Absolute, h == 0 ? 100 : h));
        body.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI Semibold", 13),
            Text = $"   {profile.Machine}    →    {profile.Target}    /    {LocalProfile.Current.Database}      •      {roots.Length} rutas",
            BackColor = ForeColor,
            ForeColor = Color.White
        });
        var auth = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
        auth.Controls.AddRange([windows, login, password, trust]);
        body.Controls.Add(auth);
        body.Controls.Add(info);
        grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Elegir", FillWeight = 45 });
        foreach (var title in new[] { "Login", "Acción SQL", "SID de usuario / login", "Archivos que se actualizarán" })
        {
            var col = grid.Columns[grid.Columns.Add(title, title)];
            col.ReadOnly = true;
            col.SortMode = DataGridViewColumnSortMode.NotSortable;
            col.FillWeight = title.StartsWith("SID") ? 175 : title.StartsWith("Archivos") ? 220 : 90;
        }
        body.Controls.Add(grid);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
        apply.BackColor = Color.FromArgb(232, 117, 22);
        actions.Controls.AddRange([probe, review, apply, resume]);
        body.Controls.Add(actions);
        body.Controls.Add(status);
        windows.CheckedChanged += (_, _) => { login.Enabled = password.Enabled = !windows.Checked; password.Clear(); Reset(); };
        login.TextChanged += (_, _) => Reset();
        password.TextChanged += (_, _) => Reset();
        trust.CheckedChanged += (_, _) => Reset();
        probe.Click += async (_, _) => await Run(Probe);
        review.Click += async (_, _) => await Run(Preview);
        apply.Click += async (_, _) => await Run(Apply);
        resume.Click += async (_, _) => await Run(Resume);
        grid.CurrentCellDirtyStateChanged += (_, _) => { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        grid.CellValueChanged += (_, _) => apply.Enabled = plan?.Instance.Writable == true && Selected().Length > 0;
        FormClosing += (_, e) => e.Cancel = busy;
        Reset();
    }

    void Reset()
    {
        plan = null;
        instance = null;
        grid.Rows.Clear();
        review.Enabled = apply.Enabled = resume.Enabled = false;
        info.Text = "Comprueba la instancia, la base y los permisos antes de revisar.";
        status.Text = "Elige la autenticación. El plan es de solo lectura. Para retomar usa el mismo equipo, destino y cuenta.";
    }

    string[] Selected() => grid.Rows.Cast<DataGridViewRow>().Where(r => r.Cells[0].Value is true)
        .Select(r => (string)r.Cells[1].Value!).ToArray();

    async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try
        {
            Controls[0].Enabled = false;
            UseWaitCursor = true;
            await action();
        }
        catch (Exception ex)
        {
            Reset();
            status.Text = ex switch
            {
                SqlException sql => $"Error SQL {sql.Number}. Verifica destino, certificado, cuenta y permisos.",
                _ => "Operación detenida. Revisa inventario, permisos y respaldos. Vuelve a probar la conexión para detectar una operación pendiente."
            };
        }
        finally { busy = false; UseWaitCursor = false; Controls[0].Enabled = true; }
    }

    SqlTarget Target() => new(profile.Target, windows.Checked ? null : login.Text.Trim(), windows.Checked ? null : password.Text, trust.Checked);

    async Task Probe()
    {
        Reset();
        if (!windows.Checked && (login.Text.Trim() == "" || password.Text == ""))
        {
            status.Text = "Indica el login SQL y la contraseña."; return;
        }
        status.Text = "Conectando…";
        var sql = Target();
        instance = await Task.Run(sql.Probe);
        var s = instance;
        static string Yes(bool b) => b ? "sí" : "no";
        info.Text = $"{s.Server}   •   SQL {s.Version}   •   {s.Database} {s.State}   •   {s.Operator}   •   Autenticación mixta: {Yes(s.MixedMode)}\r\n" +
            $"Acceso a base: {Yes(s.Identity != "")}     VIEW ANY DEFINITION: {Yes(s.ViewDefinitions)}     ALTER ANY LOGIN: {Yes(s.AlterLogin)}     ALTER ANY USER: {Yes(s.AlterUser)}";
        var pending = Packages.Pending(s);
        resume.Enabled = pending != null && s.Writable;
        review.Enabled = pending == null && s.Readable && roots.Length > 0;
        status.Text = pending != null ? "Rotación pendiente. Verifica el estado antes de continuar.\r\n" + pending :
            !s.Readable ? "Falta acceso a la base o visibilidad de las definiciones." :
            !s.Writable ? "Solo lectura. Faltan permisos o autenticación mixta." : roots.Length == 0 ?
            "Agrega al menos una ruta en la ventana principal." : "Conexión comprobada. Revisa los logins y sus archivos.";
    }

    async Task Preview()
    {
        if (instance is not { } server) return;
        plan = null;
        grid.Rows.Clear();
        apply.Enabled = false;
        var sql = Target();
        var inventory = await Task.Run(() => Inventory.Scan(profile, roots));
        if (!inventory.CanPrepare)
        {
            status.Text = "Revisa el inventario en la ventana principal. No hay cuentas o existen referencias bloqueadas.\r\n" +
                string.Join("\r\n", inventory.Items.Where(i => i.Result.Block).Select(i => i.Path + "  " + i.Result.Status));
            return;
        }
        plan = await Task.Run(() => sql.ReviewPlan(inventory, server));
        foreach (var a in plan.Accounts)
        {
            var row = grid.Rows[grid.Rows.Add(false, a.Name, a.Action, (a.UserSid ?? "Sin usuario") + "\r\n" + (a.LoginSid ?? "Sin login"),
                string.Join("\r\n", plan.Paths(a.Name)))];
            if (!a.Allowed || !server.Writable)
            {
                row.ReadOnly = true;
                row.DefaultCellStyle.BackColor = Color.MistyRose;
            }
        }
        status.Text = server.Writable ? "Selecciona los logins autorizados. Las demás conexiones se conservan." : "Solo lectura por permisos insuficientes o autenticación mixta deshabilitada.";
    }

    async Task Apply()
    {
        if (plan is not { } current) return;
        var names = Selected();
        var accounts = current.Select(names);
        using var pick = new FolderBrowserDialog { Description = "Carpeta local para respaldo y reporte, fuera de las aplicaciones", UseDescriptionForTitle = true };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        var steps = accounts.Select(a => a.Name + "   •   " + a.Action);
        if (MessageBox.Show(this, $"Instancia {current.Instance.Server} / {current.Instance.Database}\n\n" +
            string.Join("\n", steps) + "\n\nSe cambiarán credenciales en SQL y se publicarán los archivos tras verificar el acceso. ¿Continuar?",
            "Confirmar rotación", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var sql = Target();
        var parent = pick.SelectedPath;
        status.Text = "Revalidando, respaldando y aplicando. Espera a que finalice.";
        Executed = true;
        Display(await Task.Run(() => Packages.Rotate(sql, current, names, parent)));
    }

    async Task Resume()
    {
        if (instance is not { } server) return;
        if (MessageBox.Show(this, $"Se verificará el acceso en {server.Server} / {server.Database} y se publicarán únicamente los archivos pendientes si todas las pruebas pasan. No se repetirá la rotación. ¿Continuar?",
            "Recuperar operación", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var sql = Target();
        Executed = true;
        Display(await Task.Run(() => Packages.Resume(sql, server)));
    }

    void Display(Outcome result)
    {
        Reset();
        status.Text = $"SQL • {result.Sql}\r\nReporte • {Path.Combine(result.Folder, Packages.OnlineReport)}\r\n" +
            string.Join("\r\n", result.Access.Select(p => p.Key + " • " + p.Value).Concat(result.Files.Select(p => p.Key + " • " + p.Value)));
        info.Text = result.Complete ? "Acceso verificado y archivos publicados." :
            "Operación incompleta. Revisa el reporte y pulsa Probar conexión. No repitas la rotación ni restaures archivos sin verificar SQL.";
    }
}
