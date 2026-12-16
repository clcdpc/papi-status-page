using Clc.Polaris.Api.Models;
using Clc.Prtg;
using Clc.Rest;
using Newtonsoft.Json.Linq;
using papi_status_page.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace papi_status_page.Monitoring
{
    public sealed class ServerMonitor
    {
        // Version, organizations and search each contribute one timing channel.
        public const int MaxServersPerSensor = SensorResult.MaxChannels / 3;
        private const string ClientSetup = "Client setup";
        private readonly Func<PapiServer, IPolarisChecks> createChecks;

        private readonly ILogger<ServerMonitor> logger;
        private readonly HashSet<(string Server, string Operation)> failedChecks = new();
        private long nextScanId;
        private long lastAppliedScanId;

        public ServerMonitor(ILogger<ServerMonitor> logger)
            : this(server => new PolarisChecks(server), logger) { }

        internal ServerMonitor(Func<PapiServer, IPolarisChecks> createChecks, ILogger<ServerMonitor> logger = null)
        {
            this.createChecks = createChecks;
            this.logger = logger;
        }

        public async Task<PapiStatusViewModel[]> ScanAsync(IEnumerable<PapiServer> servers, bool trackHealth = true)
        {
            long scanId = trackHealth && logger != null ? Interlocked.Increment(ref nextScanId) : 0;

            // The Polaris SDK exposes synchronous calls. Each worker owns one row.
            // WhenAll returns the rows in input order regardless of completion order.
            var rows = await Task.WhenAll(servers.OrderBy(s => s.DisplayOrder)
                .Select(server => Task.Run(() => Scan(server)))).ConfigureAwait(false);
            AssignUniqueNames(rows);
            if (scanId != 0)
                LogHealthChanges(rows, scanId);
            return rows;
        }

        // Only configured servers have stable identities. Never retain request overrides.
        private void LogHealthChanges(IEnumerable<PapiStatusViewModel> rows, long scanId)
        {
            lock (failedChecks)
            {
                // Each tracked scan covers the configured list. A newer completed scan
                // supersedes this one even if this request took longer to finish.
                if (scanId <= lastAppliedScanId) return;
                lastAppliedScanId = scanId;

                foreach (var row in rows)
                {
                    // Setup appears only on failure. Reaching any API check confirms recovery.
                    if (row.Checks.Any(check => check.Name != ClientSetup) && failedChecks.Remove((row.Name, ClientSetup)))
                        logger.LogInformation("{Server} {Operation} recovered", row.Name, ClientSetup);

                    foreach (var check in row.Checks)
                    {
                        var key = (row.Name, check.Name);
                        if (!check.State && failedChecks.Add(key))
                            logger.LogWarning("{Server} {Operation} failed after {ElapsedMs} ms", row.Name, check.Name, check.ResponseTime);
                        else if (check.State && failedChecks.Remove(key))
                            logger.LogInformation("{Server} {Operation} recovered in {ElapsedMs} ms", row.Name, check.Name, check.ResponseTime);
                    }
                }
            }
        }

        private static void AssignUniqueNames(IEnumerable<PapiStatusViewModel> rows)
        {
            // Reserve configured names first so a suffix never takes another server's name.
            var reserved = new HashSet<string>(rows.Select(row => row.Name), StringComparer.OrdinalIgnoreCase);
            var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                string name = row.Name;
                if (!nextSuffix.TryGetValue(name, out int suffix))
                {
                    nextSuffix[name] = 2;
                    continue;
                }

                while (!reserved.Add($"{name} ({suffix})")) suffix++;
                row.Name = $"{name} ({suffix})";
                nextSuffix[name] = suffix + 1;
            }
        }

        private PapiStatusViewModel Scan(PapiServer server)
        {
            var row = new PapiStatusViewModel
            {
                Name = (string.IsNullOrWhiteSpace(server.Name) ? server.Hostname : server.Name).Trim()
            };
            IPolarisChecks api;
            try
            {
                api = createChecks(server);
            }
            catch (Exception ex)
            {
                row.Checks.Add(new PapiCheckResult { Name = ClientSetup, Error = Failure(ex) });
                return row;
            }
            row.Checks.Add(Check("ApiVersionGet", api.Version, response =>
            {
                if (string.IsNullOrWhiteSpace(response.Data?.Version)) return "Missing API version";
                row.Version = response.Data.Version;
                return null;
            }));
            row.Checks.Add(Check("ApiKeyValidate", api.Validate, ValidateKeyResponse));
            row.Checks.Add(Check("OrganizationsGet", api.Organizations, ValidateOrganizations, returnsRowCount: true));
            row.Checks.Add(Check("BibKeywordSearch", api.Search, ValidateSearch, returnsRowCount: true));
            return row;
        }

        private static string ValidateKeyResponse(IRestResponse<PapiResponseCommon> response)
        {
            if (response.Response.StatusCode == HttpStatusCode.NoContent || response.Data == null ||
                string.IsNullOrWhiteSpace(response.Response.Content))
                return "Missing API key validation response";

            // The SDK's non-nullable PAPIErrorCode defaults to 0 even for an empty JSON object.
            var code = JObject.Parse(response.Response.Content).GetValue("PAPIErrorCode", StringComparison.OrdinalIgnoreCase);
            return code?.Type == JTokenType.Integer && code.Value<int>() == 0
                ? null : "Missing API key validation success code";
        }

        private static string ValidateOrganizations(IRestResponse<OrganizationsGetResult> response)
        {
            var rows = response.Data?.OrganizationsGetRows;
            if (rows == null || rows.Count == 0 || rows.Any(row => row == null))
                return "Missing organization records";
            if (rows.Any(row => row.OrganizationID <= 0))
                return "Missing or invalid organization ID";

            int reported = response.Data.PAPIErrorCode;
            return rows.Count == reported ? null : $"Expected {reported} organizations, received {rows.Count}";
        }

        private static string ValidateSearch(IRestResponse<BibSearchResult> response)
        {
            var data = response.Data;
            if (data == null) return "Missing search response";
            if (data.TotalRecordsFound <= 100) return "Expected more than 100 records";

            // TotalRecordsFound covers all pages. PAPIErrorCode counts just the returned page.
            var rows = data.BibSearchRows;
            if (rows == null || rows.Count == 0 || rows.Any(row => row == null))
                return "Missing search records";
            if (rows.Any(row => row.ControlNumber <= 0))
                return "Missing or invalid search record control number";
            if (rows.Count != data.PAPIErrorCode)
                return $"Expected {data.PAPIErrorCode} search records, received {rows.Count}";
            if (rows.Count > data.TotalRecordsFound)
                return "Search page contains more records than the total matches";
            return null;
        }

        private static PapiCheckResult Check<T>(string name, Func<IRestResponse<T>> call,
            Func<IRestResponse<T>, string> validate, bool returnsRowCount = false) where T : PapiResponseCommon
        {
            var result = new PapiCheckResult { Name = name };
            try
            {
                var response = call();
                result.ResponseTime = response?.ResponseTime ?? 0;
                if (response?.Exception != null)
                    result.Error = Failure(response.Exception);
                else if (response?.Response == null)
                    result.Error = "No HTTP response";
                else if (!response.Response.IsSuccessStatusCode)
                    result.Error = $"HTTP {(int)response.Response.StatusCode} {response.Response.ReasonPhrase}";
                // OrganizationsGet and BibKeywordSearch use positive codes for rows returned.
                else if (response.Data != null && (returnsRowCount
                    ? response.Data.PAPIErrorCode < 0 : response.Data.PAPIErrorCode != 0))
                    result.Error = $"Polaris error {response.Data.PAPIErrorCode}";
                else
                    result.Error = validate(response);
            }
            catch (Exception ex)
            {
                result.Error = Failure(ex);
            }
            return result;
        }

        private static string Failure(Exception exception)
        {
            var cause = exception.GetBaseException();
            return cause is TimeoutException || cause is OperationCanceledException
                ? "Request timed out" : $"Request failed ({cause.GetType().Name})";
        }

        public static SensorResult ToSensor(IReadOnlyList<PapiStatusViewModel> rows)
        {
            var failures = rows.SelectMany(row => row.Checks.Where(check => !check.State)
                .Select(check => $"{row.Name} - {check.Message}")).ToList();
            if (failures.Count > 0)
                return new SensorResult { Error = true, Text = string.Join(" | ", failures) };

            var sensor = new SensorResult();
            foreach (var row in rows)
            {
                string prefix = rows.Count > 1 ? row.Name + " " : "";
                // Keep the three existing PRTG timing channels. Key validation still affects health.
                foreach (var check in row.Checks.Where(c => c.Name != "ApiKeyValidate"))
                    sensor.Channels.Add(new Channel(prefix + check.Name, check.ResponseTime, "ms"));
            }
            return sensor;
        }
    }
}
