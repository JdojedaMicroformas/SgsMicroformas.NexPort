using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexPort;

public sealed record LocalProfile(string Database, string Source, string Target)
{
    private static readonly Lazy<LocalProfile> Installed = new(Load);
    public static LocalProfile Current => Installed.Value;

    private static LocalProfile Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "NexPort.local.json");
        if (!File.Exists(file)) return new("DEMO_DB", "192.0.2.10", "192.0.2.20,1433");
        var profile = JsonSerializer.Deserialize<LocalProfile>(File.ReadAllBytes(file));
        if (profile is null || !Regex.IsMatch(profile.Database ?? "", @"\A[A-Za-z_][A-Za-z_0-9]{0,63}\z"))
            throw new InvalidDataException();
        try
        {
            Profile.Endpoint(profile.Source ?? "");
            Profile.Endpoint(profile.Target ?? "");
        }
        catch (InvalidOperationException) { throw new InvalidDataException(); }
        return profile;
    }
}
