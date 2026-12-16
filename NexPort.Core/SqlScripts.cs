namespace NexPort;

public static class SqlScripts
{
    public const string Resolve = """
            DECLARE @Plan TABLE(nombre sysname PRIMARY KEY, usuario sysname NULL, sidUsuario varbinary(85) NULL,
                loginActual sysname NULL, sidLogin varbinary(85) NULL, vinculado sysname NULL, accion nvarchar(100));
            INSERT @Plan
            SELECT r.nombre, u.name, u.sid, s.name, s.sid, v.name,
              CASE
                WHEN r.nombre IN (N'sa',N'dbo',N'guest') OR s.principal_id = 1 OR r.nombre LIKE N'##%'
                    THEN N'Cuenta protegida'
                WHEN u.principal_id IS NULL THEN N'Usuario ausente'
                WHEN u.principal_id <= 4 OR u.type <> 'S' OR u.authentication_type <> 1 OR DATALENGTH(u.sid) <> 16
                    THEN N'Usuario no compatible'
                WHEN s.type <> 'S' THEN N'Login no SQL'
                WHEN s.is_disabled = 1 THEN N'Login deshabilitado'
                WHEN EXISTS (SELECT 1 FROM sys.server_role_members WHERE member_principal_id=s.principal_id)
                  OR EXISTS (SELECT 1 FROM sys.server_permissions WHERE grantee_principal_id=s.principal_id
                        AND state IN ('G','W') AND permission_name <> 'CONNECT SQL')
                  OR EXISTS (SELECT 1 FROM sys.databases WHERE owner_sid IN (s.sid,u.sid))
                  OR EXISTS (SELECT 1 FROM sys.database_role_members m JOIN sys.database_principals d
                        ON d.principal_id=m.role_principal_id WHERE m.member_principal_id=u.principal_id
                        AND d.name IN ('db_owner','db_securityadmin','db_accessadmin','db_ddladmin'))
                    THEN N'Cuenta privilegiada'
                WHEN EXISTS (SELECT 1 FROM sys.database_principals o WHERE o.sid IN (s.sid,u.sid)
                             AND o.principal_id <> u.principal_id)
                  OR (v.principal_id IS NOT NULL AND (s.principal_id IS NULL OR v.principal_id <> s.principal_id))
                    THEN N'Conflicto de SID'
                WHEN s.principal_id IS NULL THEN N'Crear con SID'
                WHEN s.sid = u.sid THEN N'Rotar'
                ELSE N'Vincular y rotar'
              END
            FROM @Solicitudes r
            LEFT JOIN sys.database_principals u ON u.name=r.nombre
            LEFT JOIN sys.server_principals s ON s.name COLLATE DATABASE_DEFAULT=r.nombre
            LEFT JOIN sys.server_principals v ON v.sid=u.sid;
            SELECT nombre, usuario, CONVERT(varchar(172),sidUsuario,1) AS SID_Usuario, loginActual,
                   CONVERT(varchar(172),sidLogin,1) AS SID_Login, vinculado, accion FROM @Plan ORDER BY nombre;
            """;

    public static string ApplyOne => $"""
                IF @a=N'Crear con SID'
                    SET @cmd=N'CREATE LOGIN '+QUOTENAME(@n)+N' WITH PASSWORD='+QUOTENAME(@p,'''')
                        +N', SID='+CONVERT(nvarchar(172),@sid,1)
                        +N', DEFAULT_DATABASE=[{LocalProfile.Current.Database}], DEFAULT_LANGUAGE=[Español], CHECK_POLICY=ON, CHECK_EXPIRATION=OFF;';
                ELSE
                    SET @cmd=N'ALTER LOGIN '+QUOTENAME(@n)+N' WITH PASSWORD='+QUOTENAME(@p,'''')+N';';
                EXEC sys.sp_executesql @cmd;
                IF @a=N'Vincular y rotar'
                BEGIN
                    SET @cmd=N'ALTER USER '+QUOTENAME(@n)+N' WITH LOGIN='+QUOTENAME(@n)+N';';
                    EXEC sys.sp_executesql @cmd;
                END;
                """;

    static string Literal(string text) => "N'" + text.Replace("'", "''") + "'";

    public static string Generate(Review review, Dictionary<string, string>? passwords = null, string? confirmation = null)
    {
        var endpoint = Profile.Endpoint(review.Profile.Target);
        var host = endpoint.Groups["host"].Value;
        var instance = endpoint.Groups["instance"].Value;
        var port = endpoint.Groups["port"].Value;
        var guard = System.Net.IPAddress.TryParse(host, out _)
            ? $"ISNULL(CONVERT(nvarchar(128),CONNECTIONPROPERTY('local_net_address')),N'') <> {Literal(host)}"
            : $"ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('MachineName')),N'') <> {Literal(host.Split('.')[0])}";
        if (instance != "")
            guard += $" OR ISNULL(CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')),N'') <> {Literal(instance)}";
        if (port != "")
            guard += $" OR ISNULL(CONVERT(int,CONNECTIONPROPERTY('local_tcp_port')),0) <> {int.Parse(port)}";

        bool apply = passwords != null;
        var rows = string.Join("\n", review.Logins.Select(name =>
            $"INSERT @Solicitudes VALUES ({Literal(name)}, {(apply ? Literal(passwords![name]) : "NULL")});"));
        var sql = $"""
            -- NexPort | {LocalProfile.Current.Database} | {review.Profile.Target}
            -- {(apply ? "SECRETO. Revisar el diagnóstico antes de ejecutar el lote completo." : "Diagnóstico de solo lectura.")}
            USE [{LocalProfile.Current.Database}];
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            IF DB_NAME() <> N'{LocalProfile.Current.Database}' OR ISNULL(CONVERT(nvarchar(30),DATABASEPROPERTYEX(N'{LocalProfile.Current.Database}','Status')),N'') <> N'ONLINE'
                THROW 51001, N'Base incorrecta o no disponible.', 1;
            IF ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DEFINITION'),0) <> 1
                THROW 51002, N'Falta visibilidad de los logins.', 1;
            DECLARE @Solicitudes TABLE (nombre sysname PRIMARY KEY, clave nvarchar(128));
            {rows}
            """ + "\n";
        if (apply)
            sql += $"""
                IF {guard}
                    THROW 51003, N'No se pudo validar el destino. Compruebe host, instancia y puerto.', 1;
                IF @@TRANCOUNT <> 0 OR ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY LOGIN'),0) <> 1
                   OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','ALTER ANY USER'),0) <> 1
                    THROW 51004, N'Revise permisos y use una sesión sin transacción abierta.', 1;
                SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
                BEGIN TRY
                BEGIN TRANSACTION;
                """ + "\n";
        sql += Resolve;
        if (!apply) return sql;
        return sql + "\n" + $"""
            IF EXISTS (SELECT 1 FROM @Plan WHERE accion NOT IN (N'Crear con SID',N'Vincular y rotar',N'Rotar'))
                THROW 51005, N'Plan bloqueado. Revise el diagnóstico.', 1;
            DECLARE @n sysname, @p nvarchar(128), @sid varbinary(85), @a nvarchar(100), @cmd nvarchar(max);
            DECLARE cuentas CURSOR LOCAL FAST_FORWARD FOR
                SELECT p.nombre,r.clave,p.sidUsuario,p.accion FROM @Plan p JOIN @Solicitudes r ON r.nombre=p.nombre;
            OPEN cuentas;
            FETCH NEXT FROM cuentas INTO @n,@p,@sid,@a;
            WHILE @@FETCH_STATUS=0
            BEGIN
                {ApplyOne}
                FETCH NEXT FROM cuentas INTO @n,@p,@sid,@a;
            END;
            CLOSE cuentas;
            DEALLOCATE cuentas;
            COMMIT TRANSACTION;
            SELECT {Literal(confirmation!)} AS Confirmacion_SQL;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                THROW;
            END CATCH;
            """;
    }
}
