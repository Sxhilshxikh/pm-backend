
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Projects.Api.Domain;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Workspaces.Storage;

internal sealed class SqlWorkspaceDatabase(string connectionString)
{
    public void Initialize() => Run(write: true, session =>
    {
        session.CreateSchema();
        session.RenameAmnikonTeam();
        return true;
    });

    public T Run<T>(bool write, Func<SqlWorkspaceSession, T> action)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var acquire = new SqlCommand("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
              @Resource=N'Amnikon.Projects.Workspace', @LockMode=@mode,
              @LockOwner=N'Transaction', @LockTimeout=10000;
            SELECT @result;
            """, connection, transaction);
        acquire.Parameters.Add("@mode", SqlDbType.NVarChar, 10).Value = write ? "Exclusive" : "Shared";
        if (acquire.ExecuteScalar() is not int result || result < 0)
            throw new ApiFault(503, "The workspace is busy. Try again.");

        var output = action(new SqlWorkspaceSession(connection, transaction));
        transaction.Commit();
        return output;
    }
}

internal sealed class SqlWorkspaceSession(SqlConnection connection, SqlTransaction transaction)
{
    public void CreateSchema()
    {
        using var command = Command("""
            IF OBJECT_ID(N'dbo.ProjectRecords', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ProjectRecords (
                    SortOrder bigint IDENTITY(1,1) NOT NULL UNIQUE,
                    Module nvarchar(20) NOT NULL,
                    RecordId nvarchar(100) NOT NULL,
                    ProjectId nvarchar(100) NOT NULL,
                    Payload nvarchar(max) NOT NULL CHECK (ISJSON(Payload) = 1),
                    CONSTRAINT PK_ProjectRecords PRIMARY KEY (Module, RecordId)
                );
                CREATE INDEX IX_ProjectRecords_Project ON dbo.ProjectRecords (ProjectId, Module);
            END;
            IF OBJECT_ID(N'dbo.ProjectAudit', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ProjectAudit (
                    Id bigint IDENTITY(1,1) PRIMARY KEY,
                    ActorId nvarchar(100) NOT NULL,
                    Actor nvarchar(180) NOT NULL,
                    Action nvarchar(20) NOT NULL,
                    Module nvarchar(20) NOT NULL,
                    RecordId nvarchar(100) NOT NULL,
                    ProjectId nvarchar(100) NOT NULL,
                    PreviousStatus nvarchar(40) NULL,
                    Status nvarchar(40) NULL,
                    RecordedAt datetimeoffset(7) NOT NULL
                );
                CREATE INDEX IX_ProjectAudit_Project ON dbo.ProjectAudit (ProjectId, Id DESC);
            END;
            IF OBJECT_ID(N'dbo.ProjectRolePermissions', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ProjectRolePermissions (
                    [Role] nvarchar(24) NOT NULL PRIMARY KEY,
                    Revision int NOT NULL,
                    Payload nvarchar(max) NOT NULL CHECK (ISJSON(Payload) = 1)
                );
            END;
            IF OBJECT_ID(N'dbo.ProjectUserModuleAccess', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ProjectUserModuleAccess (
                    UserId nvarchar(100) NOT NULL PRIMARY KEY,
                    Revision int NOT NULL,
                    Payload nvarchar(max) NOT NULL CHECK (ISJSON(Payload) = 1)
                );
            END;
            """);
        command.ExecuteNonQuery();
    }

    public (int Revision, Dictionary<string, RoleModuleAccess>? Access) ReadRolePermissions(string role)
    {
        using var command = Command("SELECT Revision, Payload FROM dbo.ProjectRolePermissions WHERE [Role] = @role;");
        Text(command, "@role", 24, role);
        using var row = command.ExecuteReader(CommandBehavior.SingleRow);
        return row.Read()
            ? (row.GetInt32(0), JsonSerializer.Deserialize<Dictionary<string, RoleModuleAccess>>(row.GetString(1)))
            : (0, null);
    }

    public void SaveRolePermissions(string role, int revision, Dictionary<string, RoleModuleAccess> access)
    {
        using var command = Command("""
            UPDATE dbo.ProjectRolePermissions SET Revision = @revision, Payload = @payload WHERE [Role] = @role;
            IF @@ROWCOUNT = 0
                INSERT dbo.ProjectRolePermissions ([Role], Revision, Payload) VALUES (@role, @revision, @payload);
            """);
        Text(command, "@role", 24, role);
        Text(command, "@payload", -1, JsonSerializer.Serialize(access));
        command.Parameters.Add("@revision", SqlDbType.Int).Value = revision;
        command.ExecuteNonQuery();
    }

    public UserModuleAccess ReadUserModuleAccess(string userId)
    {
        using var command = Command("SELECT Revision, Payload FROM dbo.ProjectUserModuleAccess WHERE UserId = @userId;");
        Text(command, "@userId", 100, userId);
        using var row = command.ExecuteReader(CommandBehavior.SingleRow);
        return row.Read()
            ? new UserModuleAccess(row.GetInt32(0), JsonSerializer.Deserialize<Dictionary<string, string>>(row.GetString(1))!)
            : new UserModuleAccess(0, []);
    }

    public void SaveUserModuleAccess(string userId, UserModuleAccess access)
    {
        using var command = Command("""
            UPDATE dbo.ProjectUserModuleAccess SET Revision = @revision, Payload = @payload WHERE UserId = @userId;
            IF @@ROWCOUNT = 0
                INSERT dbo.ProjectUserModuleAccess (UserId, Revision, Payload) VALUES (@userId, @revision, @payload);
            """);
        Text(command, "@userId", 100, userId);
        Text(command, "@payload", -1, JsonSerializer.Serialize(access.Grants));
        command.Parameters.Add("@revision", SqlDbType.Int).Value = access.Revision;
        command.ExecuteNonQuery();
    }

    public Dictionary<string, List<JsonObject>> ReadRecords()
    {
        var records = Modules.ToDictionary(module => module, _ => new List<JsonObject>());
        using var command = Command("SELECT Module, Payload FROM dbo.ProjectRecords ORDER BY SortOrder DESC;");
        using var rows = command.ExecuteReader();
        while (rows.Read())
            records[rows.GetString(0)].Add(JsonNode.Parse(rows.GetString(1))!.AsObject());
        return records;
    }

    public void RenameAmnikonTeam()
    {
        using var command = Command("""
            UPDATE dbo.ProjectRecords
            SET Payload = JSON_MODIFY(Payload, '$.team', @current)
            WHERE Module = N'projects' AND JSON_VALUE(Payload, '$.team') = @previous;
            """);
        Text(command, "@current", 40, AmnikonTeam);
        Text(command, "@previous", 40, PreviousAmnikonTeam);
        command.ExecuteNonQuery();
    }

    public void SaveRecord(string module, JsonObject row, bool insert)
    {
        using var command = Command(insert
            ? """
                INSERT dbo.ProjectRecords (Module, RecordId, ProjectId, Payload)
                VALUES (@module, @record, @project, @payload);
                """
            : """
                UPDATE dbo.ProjectRecords SET Payload=@payload
                WHERE Module=@module AND RecordId=@record;
                """);
        var id = Field(row, "id");
        Text(command, "@module", 20, module);
        Text(command, "@record", 100, id);
        if (insert)
            Text(command, "@project", 100, module == "projects" ? id : Field(row, "projectId"));
        Text(command, "@payload", -1, row.ToJsonString());
        if (command.ExecuteNonQuery() != 1)
            throw new ApiFault(409, "The record changed before it could be saved. Refresh and try again.");
    }

    public void AddAudit(ProjectUser actor, string action, string module, string recordId,
        string projectId, string previousStatus, string status, DateTimeOffset timestamp)
    {
        using var command = Command("""
            INSERT dbo.ProjectAudit (ActorId, Actor, Action, Module, RecordId, ProjectId, PreviousStatus, Status, RecordedAt)
            VALUES (@actorId, @actor, @action, @module, @record, @project, @previous, @status, @time);
            """);
        Text(command, "@actorId", 100, actor.Id);
        Text(command, "@actor", 180, actor.Name);
        Text(command, "@action", 20, action);
        Text(command, "@module", 20, module);
        Text(command, "@record", 100, recordId);
        Text(command, "@project", 100, projectId);
        Text(command, "@previous", 40, string.IsNullOrEmpty(previousStatus) ? null : previousStatus);
        Text(command, "@status", 40, string.IsNullOrEmpty(status) ? null : status);
        command.Parameters.Add("@time", SqlDbType.DateTimeOffset).Value = timestamp;
        command.ExecuteNonQuery();
    }

    public List<AuditEntry> ReadAudit(string projectId)
    {
        using var command = Command("""
            SELECT TOP (200) Id, ActorId, Actor, Action, Module, RecordId, ProjectId, PreviousStatus, Status, RecordedAt
            FROM dbo.ProjectAudit WHERE ProjectId=@project ORDER BY Id DESC;
            """);
        Text(command, "@project", 100, projectId);
        var entries = new List<AuditEntry>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            entries.Add(new AuditEntry(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.GetString(4), rows.GetString(5), rows.GetString(6),
                rows.IsDBNull(7) ? null : rows.GetString(7), rows.IsDBNull(8) ? null : rows.GetString(8),
                rows.GetFieldValue<DateTimeOffset>(9).ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }
        return entries;
    }

    private SqlCommand Command(string sql) => new(sql, connection, transaction);

    private static void Text(SqlCommand command, string name, int size, string? value) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
}
