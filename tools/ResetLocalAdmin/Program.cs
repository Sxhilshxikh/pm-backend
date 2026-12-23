using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Identity;

if (Console.IsInputRedirected)
    throw new InvalidOperationException("Run this tool from an interactive terminal.");

var password = ReadPassword("New local admin password: ");
if (password.Length < 12)
    throw new InvalidOperationException("Use a new password of at least 12 characters.");
if (password != ReadPassword("Confirm the new password: "))
    throw new InvalidOperationException("The passwords do not match.");

var user = new object();
var hasher = new PasswordHasher<object>();
var hash = hasher.HashPassword(user, password);
if (hasher.VerifyHashedPassword(user, hash, password) == PasswordVerificationResult.Failed)
    throw new InvalidOperationException("Password hashing failed. SQL Server was not updated.");

var startInfo = new ProcessStartInfo("sqlcmd")
{
    UseShellExecute = false,
    RedirectStandardInput = true
};
foreach (var arg in new[] { "-S", @"localhost\SQLEXPRESS", "-E", "-C", "-d", "User", "-b", "-l", "5" })
    startInfo.ArgumentList.Add(arg);

using var sqlcmd = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start sqlcmd.");
sqlcmd.StandardInput.WriteLine($"""
    SET NOCOUNT ON;
    UPDATE dbo.Users
    SET PasswordHash = N'{hash}'
    WHERE Id = 1 AND UserName = N'admin' AND Email = N'admin@amnikon.com';
    IF @@ROWCOUNT <> 1
        THROW 50001, 'The expected local admin record was not found.', 1;
    GO
    """);
sqlcmd.StandardInput.Close();
sqlcmd.WaitForExit();
if (sqlcmd.ExitCode != 0)
    throw new InvalidOperationException("SQL Server did not confirm the password update.");
Console.WriteLine("Admin password updated.");

static string ReadPassword(string prompt)
{
    Console.Write(prompt);
    var input = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return input.ToString();
        }
        if (key.Key == ConsoleKey.Backspace && input.Length > 0)
            input.Length--;
        else if (!char.IsControl(key.KeyChar))
            input.Append(key.KeyChar);
    }
}
