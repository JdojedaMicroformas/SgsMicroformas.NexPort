# NexPort · DEMO_DB sin conexión SQL

Aplicación WinForms para Windows x64. La revisión y la preparación se ejecutan localmente sin abrir sesiones SQL ni modificar IIS. No necesita Python. La carpeta de publicación contiene el ejecutable y sus dependencias.

## Perfil local

Sin configuración se usa DEMO_DB con direcciones ficticias. Para personalizar la base y los servidores crea `NexPort.Desktop/NexPort.local.json` antes de compilar, o coloca el archivo junto a NexPort.exe. Reinicia la aplicación al cambiarlo. Usa solo nombres simples de base con letras, números y guion bajo.

```json
{
  "Database": "DEMO_DB",
  "Source": "192.0.2.10",
  "Target": "192.0.2.20,1433"
}
```

No incluyas credenciales. El perfil queda fuera de Git y se copia al compilar y publicar. Revisa los archivos locales antes de distribuir una carpeta de publicación. Mantén el mismo perfil para retomar paquetes. Los nombres de archivo de esta guía usan la base de ejemplo.

## Demostración reproducible

1. Abre `artifacts\NexPort\NexPort.exe` o ejecuta `dotnet run --project NexPort.Desktop`.
2. Pulsa **Datos ficticios**. Se crean dos carpetas temporales independientes, Cobros y Consultas. Cada una contiene un appsettings.json con comentarios, comas finales y la cuenta ficticia demo_compartido. Una usa BOM UTF-8 y la otra no. La vista previa debe mostrar dos archivos, un login y cero bloqueos.
3. Pulsa **Preparar paquete**, elige una carpeta local existente fuera de las aplicaciones y confirma el alcance. Compara los SHA-256 iniciales y finales en la ventana de resultado. La prueba termina aquí. No ejecutes el SQL de la demo.
4. El reporte identifica las rutas de los archivos ficticios. Cuando ya no necesites la prueba, elimina únicamente la carpeta temporal NexPort-Demo correspondiente y su paquete de prueba. No conserves el lote secreto en carpetas sincronizadas.

## Operación con aplicaciones de prueba

- Comprueba equipo esperado, servidor anterior y destino. Admite host, IP, instancia y puerto TCP. Usa el endpoint completo tal como figura en las cadenas, incluido el puerto si existe. El prefijo tcp es opcional.
- Pulsa **Inventariar IIS** con permisos locales de lectura de IIS. Usa **Agregar ruta** para aplicaciones o servicios adicionales. Solo se inspecciona el primer nivel de cada carpeta local. Las rutas manuales no descubren otros consumidores. Antes de rotar verifica también tareas, servicios y configuraciones externas.
- Pulsa **Revisar**. Comprueba las rutas, bases, usuarios y exclusiones. Las cuentas integradas se conservan. Un login detectado en otra base o servidor, los JSON inválidos y las referencias ambiguas bloquean la preparación. Se soportan cadenas directas de SqlClient en JSON UTF-8 o UTF-16 con BOM para UTF-16, hasta 16 MiB por archivo. Los proveedores anidados requieren revisión. La detección de secretos externos se basa en patrones conocidos.
- **Preparar paquete** vuelve a comprobar el inventario y crea una subcarpeta restringida a la cuenta actual. No reutilices paquetes antiguos. Mantén la carpeta en un disco local privado con ACL.

| Archivo | Uso |
| --- | --- |
| 01_Diagnostico_DEMO_DB.sql | Diagnóstico de solo lectura de usuarios, logins y SID. |
| 02_Aplicar_Logins_DEMO_DB.sql | **Secreto**. Contiene contraseñas nuevas. No subir, registrar ni adjuntar. |
| Cambios_DEMO_DB.dpapi | Configuraciones pendientes protegidas con DPAPI del usuario actual. |
| Reporte_DEMO_DB.json | Inventario y estados sin contraseñas ni cadenas completas. |

## Paso posterior, solo con autorización

En una instancia de pruebas revisa el diagnóstico y el destino antes de ejecutar el lote 02 completo una sola vez en SSMS. La comprobación usa la dirección TCP para IP o el nombre corto del equipo para host, más instancia o puerto cuando se especificaron. No garantiza la identidad de alias ni clústeres. Usa una sesión dedicada. Si se desconecta durante la confirmación, determina primero el estado en SQL. No repitas la rotación a ciegas.

En el equipo y con la cuenta originales abre **Aplicar o retomar paquete**, selecciona la carpeta, revisa las rutas y pega Confirmacion_SQL. Es una declaración del operador, no una prueba de acceso. El programa valida DPAPI y las huellas, crea Originales_DEMO_DB.dpapi y reemplaza cada archivo pendiente. Para retomar tras una interrupción abre el mismo paquete y consulta el reporte. Un archivo modificado por terceros detiene el proceso. Conserva el respaldo y concilia los cambios antes de continuar. No hay restauración automática de las credenciales SQL.

## Compilación y pruebas

En Windows con SDK compatible con .NET 10 ejecuta

```powershell
dotnet build SgsMicroformas.NexPort.slnx -c Release
dotnet test NexPort.Tests -c Release --logger "console;verbosity=detailed"
dotnet publish NexPort.Desktop -c Release -r win-x64 --self-contained true -o artifacts/NexPort
```

Las pruebas usan datos temporales, WinForms, ACL y DPAPI reales. La prueba de interfaz reemplaza los diálogos de carpeta y confirmación. Solo en pruebas se simula la confirmación para verificar la aplicación de copias. ScriptDom revisa la sintaxis del lote para SQL Server 2017 sin ejecutar DDL dinámico. Quedan pendientes el piloto de IIS, la validación en VM limpia Windows Server 2019 y la ejecución en SQL Server de pruebas. Producción requiere revisión del piloto y autorización explícita.
