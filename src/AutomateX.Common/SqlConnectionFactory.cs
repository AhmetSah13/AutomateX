using Microsoft.Data.SqlClient;

namespace AutomateX.Common;

/// <summary>Creates connections for Dapper read queries.</summary>
public sealed class SqlConnectionFactory(string connectionString)
{
    public SqlConnection Create() => new(connectionString);
}
