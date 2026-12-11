#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false

// Creates missing local development secrets; existing files are never changed. Usage:
//   dotnet run scripts/init-env.cs -- --accept-eula --accept-servicebus-eula
// Plaintext API passwords go to .local/dev-credentials.txt; only their hashes are given to the service.
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

const string EnvFile = ".env";
const string CredentialsFile = ".local/dev-credentials.txt";
const string ServiceBusEnvFile = ".local/servicebus.env";

// The Web SDK starts the app in the script directory; paths below are relative to the repository root.
var scriptDirectory = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
Directory.SetCurrentDirectory(Path.Combine(scriptDirectory, ".."));
Directory.CreateDirectory(".local");

if (File.Exists(EnvFile))
{
    Console.WriteLine($"{EnvFile} already exists; left unchanged.");
}
else
{
    var acceptEula = args.Contains("--accept-eula") ? "Y" : "";
    var hasher = new PasswordHasher<object>();
    var adminPassword = Secret(12);
    var operatorPassword = Secret(12);

    File.WriteAllLines(EnvFile,
    [
        $"MSSQL_ACCEPT_EULA={acceptEula}",
        $"MSSQL_SA_PASSWORD={SqlPassword()}",
        $"WORKFLOW_DB_PASSWORD={SqlPassword()}",
        $"EXECUTION_DB_PASSWORD={SqlPassword()}",
        $"JWT_SIGNING_KEY={Secret(48)}",
        $"DEV_ADMIN_PASSWORD_HASH={hasher.HashPassword(new object(), adminPassword)}",
        $"DEV_OPERATOR_PASSWORD_HASH={hasher.HashPassword(new object(), operatorPassword)}",
    ]);
    File.WriteAllLines(CredentialsFile, [$"admin={adminPassword}", $"operator={operatorPassword}"]);

    Console.WriteLine($"Created {EnvFile} and {CredentialsFile} (both ignored by Git).");
    if (acceptEula.Length == 0)
    {
        Console.WriteLine($"Review the SQL Server EULA and set MSSQL_ACCEPT_EULA=Y in {EnvFile} to accept it.");
    }
}

if (File.Exists(ServiceBusEnvFile))
{
    Console.WriteLine($"{ServiceBusEnvFile} already exists; left unchanged.");
}
else
{
    // Read by both the emulator and its SQL Server; the variable names are fixed by those images.
    var accept = args.Contains("--accept-servicebus-eula") ? "Y" : "N";
    File.WriteAllLines(ServiceBusEnvFile, [$"ACCEPT_EULA={accept}", $"MSSQL_SA_PASSWORD={SqlPassword()}"]);

    Console.WriteLine($"Created {ServiceBusEnvFile} (ignored by Git).");
    if (accept == "N")
    {
        Console.WriteLine($"Review the Service Bus emulator EULA and set ACCEPT_EULA=Y in {ServiceBusEnvFile} to accept it.");
    }
}

return 0;

static string Secret(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes));

// Hex alone can miss a character class that SQL Server's password policy requires.
static string SqlPassword() => $"Sql_{Secret(20)}";
