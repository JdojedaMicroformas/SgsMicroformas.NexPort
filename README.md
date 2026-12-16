# NexPort · Migración de conexiones SQL

Aplicación WinForms para Windows x64. Ofrece preparación local sin conexión y rotación conectada a SQL Server. Comparte inventario de archivos, diagnóstico por SID y respaldo cifrado entre ambos modos. No necesita Python.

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

## Fase 2 · Rotación con conexión SQL

1. Comprueba equipo, origen y destino. Carga las rutas manuales e IIS en la ventana principal. Incluye todos los consumidores conocidos. No ejecutes en paralelo otro cambio de las mismas cuentas.
2. En **Conexión y rotación SQL** elige Windows o desmarca la casilla para proporcionar una cuenta SQL. **Probar conexión** muestra el servidor real, la versión, la base del perfil, el operador y los permisos. El cifrado está activo. La excepción de certificado solo se usa en laboratorios con certificados de prueba.
3. **Revisar plan** vuelve a leer las carpetas y consulta los metadatos. Requiere acceso a la base y VIEW ANY DEFINITION. Revisa ambos SID, la operación propuesta y las rutas. Selecciona únicamente las cuentas aprobadas. Para aplicar se comprueban el modo mixto, ALTER ANY LOGIN y ALTER ANY USER. Las cuentas bloqueadas no se pueden elegir.
4. **Aplicar cambios** pide una carpeta local fuera de las aplicaciones y confirmación. Se verifica el inventario antes de empezar y justo antes de confirmar la transacción. La instancia, los permisos y cada mapeo se vuelven a consultar. Se crea un respaldo DPAPI antes del cambio y una sola clave aleatoria por cuenta seleccionada. Se conservan las demás cadenas del mismo archivo.
5. Tras confirmar, se abre una conexión física nueva por login, sin pool ni reintentos automáticos. Se comprueban servidor, base, usuario y SID. Solo si todos pasan se reemplazan los archivos pendientes. Entre el cambio de SQL y la publicación puede haber indisponibilidad. Programa una ventana de mantenimiento.

### Estado y recuperación

La carpeta restringida contiene el respaldo de originales, `Operacion.dpapi` y `Resultado_SQL.json`. El reporte separa resultado de SQL, prueba de acceso por cuenta y estado por ruta. El diario protegido contiene las claves nuevas y los datos necesarios para reanudar. No lo distribuyas. El operador administrativo vuelve a autenticarse al retomar.

Si se pierde la respuesta de COMMIT, el resultado queda **indeterminado**. No repitas la rotación ni restaures archivos. La marca local en `%LOCALAPPDATA%\NexPort\Pendientes` bloquea otra rotación desde ese perfil para la misma instancia y base. No coordina otros equipos ni otras cuentas de Windows.

Vuelve a **Probar conexión** con el mismo equipo, cuenta, destino y operador. Pulsa **Verificar y retomar**. Se prueban las claves protegidas y los SID sin ejecutar DDL. Un archivo modificado externamente se conserva. Si no se confirma el acceso, la operación queda pendiente para conciliación con el administrador de SQL. La imposibilidad de conectar no demuestra una reversión. El respaldo de archivos no revierte las claves de SQL.

## Compilación y pruebas

En Windows con SDK compatible con .NET 10 ejecuta

```powershell
dotnet build SgsMicroformas.NexPort.slnx -c Release
dotnet test NexPort.Tests -c Release --logger "console;verbosity=detailed"
dotnet publish NexPort.Desktop -c Release -r win-x64 --self-contained true -o artifacts/NexPort
```

Las pruebas de Fase 1 usan datos temporales, WinForms, ACL y DPAPI reales. La prueba de interfaz reemplaza los diálogos de carpeta y confirmación. Se simula la confirmación de SSMS para aplicar copias. ScriptDom revisa la sintaxis del lote.

La prueba de integración conectada es opcional. Requiere Docker Desktop local en modo Linux, la imagen oficial de SQL Server 2017 y aceptación de la licencia Developer para pruebas. Si aceptas esa licencia, ejecuta en PowerShell desde la raíz del repositorio

```powershell
docker pull mcr.microsoft.com/mssql/server:2017-latest
$env:NEXPORT_SQL2017_TEST = '1'
try {
    dotnet test NexPort.Tests -c Release --logger "console;verbosity=detailed" --logger "trx;LogFileName=Fase2.trx" --results-directory artifacts
} finally {
    Remove-Item Env:NEXPORT_SQL2017_TEST
}
```

La prueba crea y elimina su propio contenedor con un puerto de loopback, una base ficticia restaurada y cuentas temporales. Un intermediario TCP local descarta la respuesta del COMMIT para comprobar la recuperación ante una desconexión real. El perfil aporta el nombre de la base, nunca el servidor de pruebas. El piloto de IIS, Windows Server 2019 limpio y autenticación integrada en el dominio deben validarse en el entorno de destino. Producción requiere autorización explícita.
