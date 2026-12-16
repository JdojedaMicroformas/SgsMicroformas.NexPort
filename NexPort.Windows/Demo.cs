using System.Text;

namespace NexPort;

public static class Demo
{
    public static Root[] Create(string folder)
    {
        return new[] { "Cobros", "Consultas" }.Select(name =>
        {
            var path = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
            var content = $$"""
                {
                  // Ejemplo sin credenciales reales
                  "Etiqueta": "Prueba de conservación",
                  "ConnectionStrings": {
                    "Datos": "Server=192.0.2.10;Database={{LocalProfile.Current.Database}};User Id=demo_compartido;Password=Ficticia_123;Encrypt=True;",
                  },
                }
                """;
            File.WriteAllText(Path.Combine(path, "appsettings.json"), content, new UTF8Encoding(name == "Cobros"));
            return new Root("Demo", "/" + name, path);
        }).ToArray();
    }
}
