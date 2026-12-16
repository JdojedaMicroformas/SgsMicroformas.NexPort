using Microsoft.Web.Administration;

namespace NexPort;

public static class Inventory
{
    public static Root[] Iis()
    {
        using var manager = new ServerManager();
        return (from site in manager.Sites
                from app in site.Applications
                from dir in app.VirtualDirectories
                where dir.Path == "/"
                select new Root(site.Name, app.Path, Environment.ExpandEnvironmentVariables(dir.PhysicalPath))).ToArray();
    }

    internal static string Local(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':'))
            throw new InvalidOperationException("Se requiere una ruta de disco local.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(full).DriveType != DriveType.Fixed || full == Path.GetPathRoot(full))
            throw new InvalidOperationException("Selecciona una subcarpeta de un disco local fijo.");
        for (string? part = full; part != null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("No se admiten enlaces ni uniones de directorio.");
        return full;
    }

    internal static byte[] Read(string path)
    {
        using var stream = File.OpenRead(Local(path));
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static Review Scan(Profile profile, Root[] roots)
    {
        profile.Validate();
        List<Item> items = [];
        foreach (var root in roots)
        {
            try
            {
                var paths = Directory.GetFiles(Local(root.Folder), "appsettings*.json", SearchOption.TopDirectoryOnly)
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (paths.Length == 0) items.Add(new(root, "", "", new("", "", "", "Sin archivos")));
                foreach (var path in paths)
                {
                    try
                    {
                        var bytes = Read(path);
                        var hash = Settings.Hash(bytes);
                        foreach (var result in Settings.Read(bytes, profile).Findings)
                            items.Add(new(root, path, hash, result));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                        or InvalidDataException or System.Text.Json.JsonException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    {
                        items.Add(new(root, path, "", Settings.Pending("No se pudo leer o interpretar el JSON")));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                items.Add(new(root, "", "", Settings.Pending("Carpeta inaccesible o no local")));
            }
        }
        var review = new Review(profile, roots, items.ToArray());
        var names = review.Logins;
        return review with
        {
            Items = items.Select(i => i.Result.Status == "Fuera del alcance" &&
            names.Contains(i.Result.Login, StringComparer.OrdinalIgnoreCase)
            ? i with { Result = i.Result with { Status = "Login compartido fuera del alcance", Block = true } } : i).ToArray()
        };
    }
}
