using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using papi_status_page.Models;
using System.Globalization;

namespace papi_status_page.Configuration;

internal static class ServerConfiguration
{
    internal static bool HasRequiredFields(PapiServer server) =>
        !string.IsNullOrWhiteSpace(server?.Hostname) &&
        !string.IsNullOrWhiteSpace(server.AccessId) &&
        !string.IsNullOrWhiteSpace(server.AccessKey);

    internal static bool IsValidConfiguredServer(PapiServer server) =>
        HasRequiredFields(server) &&
        Uri.TryCreate(server.Hostname, UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
        url.IsWellFormedOriginalString() &&
        !url.Host.Equals("papi.example.org", StringComparison.OrdinalIgnoreCase) &&
        !server.AccessId.Trim().Equals("<access ID>", StringComparison.OrdinalIgnoreCase) &&
        !server.AccessKey.Trim().Equals("<access key>", StringComparison.OrdinalIgnoreCase);

    // Bind one entry at a time. Keep invalid entries in place for dashboard warnings.
    internal static List<PapiServer> Read(IConfiguration configuration)
    {
        var servers = new List<PapiServer>();
        foreach (var section in configuration.GetSection("Servers").GetChildren())
        {
            if (section.Key != servers.Count.ToString(CultureInfo.InvariantCulture))
                throw new FormatException("Expected a server array.");

            // Only an omitted order gets the model default. The binder can otherwise
            // turn null into zero, ignore nested values, or accept hexadecimal text.
            var order = section.GetChildren().FirstOrDefault(field =>
                field.Key.Equals(nameof(PapiServer.DisplayOrder), StringComparison.OrdinalIgnoreCase));
            if (order != null && !int.TryParse(order.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                servers.Add(null);
                continue;
            }

            try
            {
                servers.Add(section.Get<PapiServer>());
            }
            catch (InvalidOperationException)
            {
                servers.Add(null);
            }
        }
        return servers;
    }

    // A custom request still carries a base64-encoded JSON array.
    internal static List<PapiServer> ParseOverride(string json) =>
        JArray.Parse(json).Select(entry =>
        {
            try
            {
                return entry.Type == JTokenType.Object ? entry.ToObject<PapiServer>() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }).ToList();
}
