namespace NexPort;

public sealed record Instance(string Server, string Version, string Database, string State, string Identity,
    string Operator, bool ViewDefinitions, bool AlterLogin, bool AlterUser, bool MixedMode)
{
    public bool Readable => State == "ONLINE" && Identity.Length > 0 && ViewDefinitions;
    public bool Writable => Readable && AlterLogin && AlterUser && MixedMode;
}

public sealed record Account(string Name, string? UserSid, string? LoginSid, string Action)
{
    public bool Allowed => UserSid is not null && Action is "Crear con SID" or "Vincular y rotar" or "Rotar";
}

public record ConnectedPlan(Review Inventory, Instance Instance, Account[] Accounts)
{
    public string[] Paths(string name) => Inventory.Items
        .Where(i => i.Result.Status == Review.Ready && name.Equals(i.Result.Login, StringComparison.OrdinalIgnoreCase))
        .Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public Account[] Select(string[] names)
    {
        var selected = Accounts.Where(a => names.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (!Instance.Writable || !Inventory.CanPrepare || names.Length == 0 || names.Length != selected.Length ||
            selected.Any(a => !a.Allowed || Paths(a.Name).Length == 0))
            throw new InvalidOperationException("Revisa permisos, cuentas seleccionadas y bloqueos.");
        return selected;
    }
}
