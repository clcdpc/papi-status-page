using Dapper;
using Microsoft.Data.SqlClient;

namespace papi_status_page.Configuration;

internal static class ApiKeyValidator
{
    internal static async Task<bool> ValidateAsync(HttpRequest request, IConfiguration configuration)
    {
        var token = request.HttpContext.RequestAborted;
        string key = request.Headers["x-api-key"];
        if (string.IsNullOrWhiteSpace(key))
            key = request.Query["api_key"];
        if (string.IsNullOrWhiteSpace(key) && request.HasFormContentType)
            key = (await request.ReadFormAsync(token))["api_key"];
        if (string.IsNullOrWhiteSpace(key))
            key = request.Cookies["api_key"];
        if (string.IsNullOrWhiteSpace(key)) return false;

        var source = configuration["db_server"];
        var service = configuration["application_name"];
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(service))
            throw new InvalidOperationException("API key validation is not configured.");

        var connectionString = new SqlConnectionStringBuilder
        {
            DataSource = source,
            InitialCatalog = "clc_web_membership",
            IntegratedSecurity = true
        };
        await using var connection = new SqlConnection(connectionString.ConnectionString);
        const string sql = "select [Key] from ApiKeys where Service = @service";
        var keys = await connection.QueryAsync<string>(
            new CommandDefinition(sql, new { service }, cancellationToken: token));
        return keys.Contains(key, StringComparer.Ordinal);
    }
}
