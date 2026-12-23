
using System.Data;
using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Projects.Api.Domain;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Authentication;

internal sealed class WorkspaceAccounts(string connectionString)
{
    private static readonly PasswordHasher<object> Hasher = new();
    private static readonly object PasswordContext = new();
    private static readonly string DummyHash = Hasher.HashPassword(PasswordContext,
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));

    public void Initialize()
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = new SqlCommand("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource=N'Amnikon.Projects.UserSchema',
              @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=10000;
            IF @result < 0 THROW 50001, 'User schema is busy.', 1;

            IF COL_LENGTH(N'dbo.Users', N'Role') IS NULL
            BEGIN
                ALTER TABLE dbo.Users ADD [Role] nvarchar(24) NOT NULL
                    CONSTRAINT DF_Users_Role DEFAULT (N'Member');
                EXEC(N'UPDATE dbo.Users SET [Role] = N''Administrator'' WHERE Id=1 AND UserName=N''admin'';');
            END;
            IF COL_LENGTH(N'dbo.Users', N'Team') IS NULL
                ALTER TABLE dbo.Users ADD Team nvarchar(40) NULL;
            """, connection, transaction);
        command.ExecuteNonQuery();
        using var renameTeam = new SqlCommand("""
            UPDATE dbo.Users SET Team = @current WHERE Team = @previous;
            """, connection, transaction);
        renameTeam.Parameters.Add("@current", SqlDbType.NVarChar, 40).Value = AmnikonTeam;
        renameTeam.Parameters.Add("@previous", SqlDbType.NVarChar, 40).Value = PreviousAmnikonTeam;
        renameTeam.ExecuteNonQuery();
        transaction.Commit();
    }

    public Task<WorkspaceAccount?> FindByIdAsync(string actorId, CancellationToken cancellationToken)
    {
        return TryUserId(actorId, out var id)
            ? FindAsync("Id = @key", SqlDbType.Int, id, cancellationToken)
            : Task.FromResult<WorkspaceAccount?>(null);
    }

    public async Task<WorkspaceAccount?> VerifyAsync(string email, string password, CancellationToken cancellationToken)
    {
        var account = await FindAsync("Email = @key", SqlDbType.NVarChar, email, cancellationToken);
        var valid = account is not null && !string.IsNullOrWhiteSpace(account.PasswordHash);
        try
        {
            var result = Hasher.VerifyHashedPassword(PasswordContext, valid ? account!.PasswordHash : DummyHash, password);
            return valid && result != PasswordVerificationResult.Failed ? account : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public async Task<List<ProjectUser>> ListAsync(ProjectUser actor, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SELECT Id, UserName, Email, [Role], Team
            FROM dbo.Users
            WHERE @allTeams = 1 OR Team = @team
            ORDER BY UserName, Id;
            """, connection);
        command.Parameters.Add("@allTeams", SqlDbType.Bit).Value = actor.Role == Administrator;
        command.Parameters.Add("@team", SqlDbType.NVarChar, 40).Value = (object?)actor.Team ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var users = new List<ProjectUser>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var user = ReadUser(reader);
            users.Add(actor.Role == Administrator ? user : user with { Email = "" });
        }
        return users;
    }

    public async Task<ProjectUser> CreateAsync(ProjectUser actor, CreateWorkspaceUser input,
        CancellationToken cancellationToken)
    {
        var name = input.Name?.Trim();
        var email = input.Email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
            throw new ApiFault(400, "Enter a user name of up to 100 characters.");
        if (string.IsNullOrEmpty(email) || email.Length > 254 ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email)
            throw new ApiFault(400, "Enter a valid email address.");
        if (input.Password is null || input.Password.Length is < 12 or > 256)
            throw new ApiFault(400, "Use a password between 12 and 256 characters.");
        if (!CanAssignRole(input.Role))
            throw new ApiFault(400, "Choose a valid role.");
        if (input.Team is null || !Teams.Contains(input.Team))
            throw new ApiFault(400, "Choose a team.");

        var hash = Hasher.HashPassword(PasswordContext, input.Password);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await DemandCurrentAdministrator(actor, connection, transaction, cancellationToken);
        await using var command = new SqlCommand("""
            INSERT dbo.Users (UserName, Email, PasswordHash, [Role], Team)
            OUTPUT INSERTED.Id
            VALUES (@name, @email, @hash, @role, @team);
            """, connection, transaction);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = name;
        command.Parameters.Add("@email", SqlDbType.NVarChar, 254).Value = email;
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 256).Value = hash;
        command.Parameters.Add("@role", SqlDbType.NVarChar, 24).Value = input.Role!;
        command.Parameters.Add("@team", SqlDbType.NVarChar, 40).Value = input.Team;
        try
        {
            var result = await command.ExecuteScalarAsync(cancellationToken);
            if (result is not int id)
                throw new InvalidOperationException("SQL Server did not return the new user ID.");
            await transaction.CommitAsync(cancellationToken);
            return new ProjectUser(ActorId(id), email, name, input.Role!, input.Team);
        }
        catch (SqlException error) when (error.Number is 2601 or 2627)
        {
            throw new ApiFault(409, "That user name or email is already in use.");
        }
    }

    public async Task<ProjectUser> ChangeRoleAsync(ProjectUser actor, string actorId, ChangeWorkspaceRole input,
        CancellationToken cancellationToken)
    {
        if (!TryUserId(actorId, out var id))
            throw new ApiFault(404, "User not found.");
        if (!CanAssignRole(input.Role) || !CanAssignRole(input.PreviousRole))
            throw new ApiFault(400, "Choose a valid role.");
        if (input.Team is not null && !Teams.Contains(input.Team))
            throw new ApiFault(400, "Choose a valid team.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await DemandCurrentAdministrator(actor, connection, transaction, cancellationToken);
        await using var lookup = new SqlCommand("""
            SELECT Id, UserName, Email, [Role], Team FROM dbo.Users WHERE Id = @id;
            """, connection, transaction);
        lookup.Parameters.Add("@id", SqlDbType.Int).Value = id;
        ProjectUser current;
        await using (var reader = await lookup.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new ApiFault(404, "User not found.");
            current = ReadUser(reader);
        }
        if (current.Role != input.PreviousRole)
            throw new ApiFault(409, "This assignment has changed. Refresh the page and try again.");
        var team = current.Team ?? (input.Role == Administrator ? null : input.Team);
        if (input.Role != Administrator && team is null)
            throw new ApiFault(400, "Choose a team for this role.");
        if (current.Role == Administrator && input.Role != Administrator)
        {
            await using var check = new SqlCommand("""
                SELECT COUNT(*) FROM dbo.Users
                WHERE Id <> @id AND [Role] = @admin AND NULLIF(LTRIM(RTRIM(PasswordHash)), N'') IS NOT NULL;
                """, connection, transaction);
            check.Parameters.Add("@id", SqlDbType.Int).Value = id;
            check.Parameters.Add("@admin", SqlDbType.NVarChar, 24).Value = Administrator;
            if (await check.ExecuteScalarAsync(cancellationToken) is not int count || count == 0)
                throw new ApiFault(409, "Assign Administrator to another user before changing the last administrator's role.");
        }
        await using var command = new SqlCommand("""
            UPDATE dbo.Users SET [Role] = @role, Team = @team
            WHERE Id = @id AND [Role] = @previousRole;
            """, connection, transaction);
        command.Parameters.Add("@id", SqlDbType.Int).Value = id;
        command.Parameters.Add("@role", SqlDbType.NVarChar, 24).Value = input.Role!;
        command.Parameters.Add("@previousRole", SqlDbType.NVarChar, 24).Value = input.PreviousRole!;
        command.Parameters.Add("@team", SqlDbType.NVarChar, 40).Value = (object?)team ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new ApiFault(409, "This assignment has changed. Refresh the page and try again.");
        await transaction.CommitAsync(cancellationToken);
        return current with { Role = input.Role!, Team = team };
    }

    private static async Task DemandCurrentAdministrator(ProjectUser actor, SqlConnection connection,
        SqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (!TryUserId(actor.Id, out var id))
            throw new ApiFault(403, "Only an administrator can manage users.");
        await using var command = new SqlCommand("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource=N'Amnikon.Projects.UserRoles',
              @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=10000;
            IF @result < 0
                SELECT -1;
            ELSE
                SELECT COUNT(*) FROM dbo.Users WHERE Id = @id AND [Role] = @admin;
            """, connection, transaction);
        command.Parameters.Add("@id", SqlDbType.Int).Value = id;
        command.Parameters.Add("@admin", SqlDbType.NVarChar, 24).Value = Administrator;
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is int code && code == -1)
            throw new ApiFault(503, "User roles are busy. Try again.");
        if (result is not 1)
            throw new ApiFault(403, "Only an administrator can manage users.");
    }

    private async Task<WorkspaceAccount?> FindAsync(string predicate, SqlDbType keyType, object key,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        // Predicate is selected by the two callers above; the lookup value is parameterized.
        await using var command = new SqlCommand($"""
            SELECT Id, UserName, Email, [Role], Team, PasswordHash
            FROM dbo.Users WHERE {predicate};
            """, connection);
        var parameter = command.Parameters.Add("@key", keyType);
        if (keyType == SqlDbType.NVarChar)
            parameter.Size = 254;
        parameter.Value = key;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(5))
            return null;
        var user = ReadUser(reader);
        if (user.Role == Administrator)
            return new WorkspaceAccount(user, reader.GetString(5));
        if (CanAssignRole(user.Role)
            && user.Team is not null && Teams.Contains(user.Team))
            return new WorkspaceAccount(user, reader.GetString(5));
        return null;
    }

    private static ProjectUser ReadUser(SqlDataReader reader) => new(
        ActorId(reader.GetInt32(0)), reader.GetString(2), reader.GetString(1), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4));

    private static string ActorId(int id) => id == 1 ? ProjectUser.Local.Id
        : "user-" + id.ToString(CultureInfo.InvariantCulture);

    private static bool TryUserId(string actorId, out int id)
    {
        id = 1;
        return actorId == ProjectUser.Local.Id || (actorId.StartsWith("user-", StringComparison.Ordinal) &&
            int.TryParse(actorId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 1);
    }
}

internal sealed record WorkspaceAccount(ProjectUser WorkspaceUser, string PasswordHash)
{
    public string SessionVersion => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PasswordHash)));
}

internal sealed record CreateWorkspaceUser(string? Name, string? Email, string? Password, string? Role, string? Team);
internal sealed record ChangeWorkspaceRole(string? Role, string? PreviousRole, string? Team);
