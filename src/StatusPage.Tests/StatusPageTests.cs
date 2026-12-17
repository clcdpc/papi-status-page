using Clc.Polaris.Api.Models;
using Clc.Rest;
using Clc.Rest.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using papi_status_page.Configuration;
using papi_status_page.Controllers;
using papi_status_page.Models;
using papi_status_page.Monitoring;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

public class StatusPageTests
{
    private const string DefaultConfig =
        @"[{""Name"":""Main"",""Hostname"":""https://main.example.org"",""AccessId"":""test"",""AccessKey"":""test""}]";

    private static HomeController Controller(FakeChecks checks = null, Func<string> config = null,
        Func<Task<bool>> allowOverride = null)
    {
        return new HomeController(new ServerMonitor(_ => checks ?? new FakeChecks()),
            () => ReadServers(config?.Invoke() ?? DefaultConfig), _ => allowOverride?.Invoke() ?? Task.FromResult(false),
            NullLogger<HomeController>.Instance);
    }

    private static List<PapiServer> ReadServers(string json)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes("{\"Servers\":" + json + "}"));
        using var config = new ConfigurationManager();
        config.AddJsonStream(data);
        return ServerConfiguration.Read(config);
    }

    private static async Task<XElement> Sensor(HomeController controller)
    {
        var result = Assert.IsType<ContentResult>(await controller.Index(format: "prtg"));
        Assert.Equal("application/xml", result.ContentType);
        return XElement.Parse(result.Content);
    }

    private static async Task<PapiStatusViewModel> Dashboard(HomeController controller)
    {
        var view = Assert.IsType<ViewResult>(await controller.Index());
        return Assert.Single(Assert.IsType<List<PapiStatusViewModel>>(view.Model));
    }

    [Fact]
    public async Task HealthyScanUsesActualVersionTimingAndExistingChannelNames()
    {
        var controller = Controller();
        var row = await Dashboard(controller);
        Assert.True(row.State);
        Assert.Equal("7.0", row.Version);
        var xml = await Sensor(controller);
        Assert.Null(xml.Element("error"));
        var results = xml.Elements("result").ToList();
        Assert.Equal(new[] { "ApiVersionGet", "OrganizationsGet", "BibKeywordSearch" },
            results.Select(r => r.Element("channel").Value));
        Assert.Equal(new[] { "10", "30", "40" }, results.Select(r => r.Element("value").Value));
        Assert.All(results, r => Assert.Equal("ms", r.Element("customUnit").Value));
    }

    [Theory]
    [InlineData("ApiVersionGet", "HTTP 503")]
    [InlineData("ApiKeyValidate", "HTTP 401")]
    [InlineData("OrganizationsGet", "No HTTP response")]
    [InlineData("BibKeywordSearch", "Expected more than 100 records")]
    public async Task DashboardAndPrtgAgreeOnFailedChecks(string operation, string reason)
    {
        var checks = new FakeChecks();
        switch (operation)
        {
            case "ApiVersionGet": checks.VersionResult.Response = Http(HttpStatusCode.ServiceUnavailable); break;
            case "ApiKeyValidate": checks.KeyResult.Response = Http(HttpStatusCode.Unauthorized); break;
            case "OrganizationsGet": checks.OrganizationResult.Response = null; break;
            case "BibKeywordSearch": checks.SearchResult.Data.TotalRecordsFound = 100; break;
        }
        var controller = Controller(checks);
        var row = await Dashboard(controller);
        Assert.False(row.State);
        Assert.Equal(operation, Assert.Single(row.Checks, c => !c.State).Name);
        var xml = await Sensor(controller);
        Assert.Equal("1", xml.Element("error").Value);
        Assert.Empty(xml.Elements("result"));
        var message = xml.Element("text").Value;
        Assert.Contains("Main", message);
        Assert.Contains(operation, message);
        Assert.Contains(reason, message);
    }

    [Fact]
    public async Task ReturnedExceptionTakesPrecedenceOverHttpStatus()
    {
        var checks = new FakeChecks();
        checks.SearchResult.Exception = new TimeoutException();
        var row = await Dashboard(Controller(checks));
        Assert.False(row.State);
        Assert.Contains("timed out", row.Checks.Last().Error);
    }

    [Fact]
    public async Task TimeoutLeavesOtherChecksAndServersIntact()
    {
        var monitor = new ServerMonitor(server => new FakeChecks { ThrowTimeout = server.Name == "First" });
        var rows = await monitor.ScanAsync(new[]
        {
            new PapiServer { Name = "First" }, new PapiServer { Name = "Second" }
        });
        Assert.False(rows[0].State);
        Assert.Contains("timed out", rows[0].Checks.First().Error);
        Assert.True(rows[0].Checks.Last().State);
        Assert.True(rows[1].State);
        Assert.Contains("First - ApiVersionGet", ServerMonitor.ToSensor(rows).Text);
    }

    [Fact]
    public async Task ClientSetupFailureDoesNotAbortTheScan()
    {
        var monitor = new ServerMonitor(server => server.Name == "First"
            ? throw new InvalidOperationException() : new FakeChecks());
        var rows = await monitor.ScanAsync(new[]
        {
            new PapiServer { Name = "First" }, new PapiServer { Name = "Second" }
        });
        Assert.False(rows[0].State);
        Assert.True(rows[1].State);
        Assert.Contains("First - Client setup", ServerMonitor.ToSensor(rows).Text);
    }

    [Fact]
    public async Task ConcurrentScansKeepEveryRowInDisplayOrder()
    {
        var checks = new FakeChecks();
        var monitor = new ServerMonitor(_ => checks);
        var servers = Enumerable.Range(1, 100).Reverse()
            .Select(i => new PapiServer { Name = i.ToString(), DisplayOrder = i }).ToList();
        var scans = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => monitor.ScanAsync(servers)));
        foreach (var rows in scans)
            Assert.Equal(Enumerable.Range(1, 100).Select(i => i.ToString()), rows.Select(r => r.Name));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("bad json")]
    public async Task InvalidConfigurationCannotReportSuccess(string config)
    {
        var controller = Controller(config: () => config);
        var view = Assert.IsType<ViewResult>(await controller.Index());
        Assert.NotNull(view.ViewData["ConfigurationError"]);
        var xml = await Sensor(controller);
        Assert.Equal("1", xml.Element("error").Value);
        Assert.Empty(xml.Elements("result"));
    }

    [Fact]
    public async Task MissingFileReturnsAConfigurationError()
    {
        var xml = await Sensor(Controller(config: () => throw new FileNotFoundException()));
        Assert.Contains("configuration", xml.Element("text").Value);
    }

    [Fact]
    public async Task DatabaseFailureOnlyAffectsCustomChecks()
    {
        int calls = 0;
        var controller = Controller(allowOverride: () =>
        {
            calls++;
            throw new InvalidOperationException("Offline");
        });
        Assert.True((await Dashboard(controller)).State);
        Assert.Equal(0, calls);
        var result = Assert.IsType<ContentResult>(await controller.Index(format: "prtg", hostname: "custom"));
        var xml = XElement.Parse(result.Content);
        Assert.Equal("1", xml.Element("error").Value);
        Assert.Contains("unavailable", xml.Element("text").Value);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InvalidCustomConfigurationDoesNotFallBackToDefaultServers()
    {
        var controller = Controller(allowOverride: () => Task.FromResult(true));
        var result = Assert.IsType<ContentResult>(await controller.Index(format: "prtg", config: "invalid!"));
        Assert.Equal("1", XElement.Parse(result.Content).Element("error").Value);
    }

    [Fact]
    public async Task ValidCustomServerDoesNotReadDefaultConfig()
    {
        var controller = Controller(config: () => throw new FileNotFoundException(),
            allowOverride: () => Task.FromResult(true));
        var view = Assert.IsType<ViewResult>(await controller.Index(
            hostname: "example.org", accessId: "test", accessKey: "test"));
        var row = Assert.Single(Assert.IsType<List<PapiStatusViewModel>>(view.Model));
        Assert.Equal("example.org", row.Name);
        Assert.True(row.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "", false)]
    [InlineData(HttpStatusCode.OK, "", false)]
    [InlineData(HttpStatusCode.OK, "  ", false)]
    [InlineData(HttpStatusCode.OK, "{}", true)]
    [InlineData(HttpStatusCode.OK, "{\"PAPIErrorCode\":null}", true)]
    [InlineData(HttpStatusCode.OK, "{\"PAPIErrorCode\":0}", false)]
    public async Task KeyValidationRequiresExplicitSuccessAndData(HttpStatusCode status, string body, bool hasData)
    {
        var checks = new FakeChecks();
        checks.KeyResult.Response = Http(status, body);
        if (!hasData) checks.KeyResult.Data = null;
        await AssertFailedCheck(checks, "ApiKeyValidate");
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(2, -1)]
    [InlineData(0, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    public async Task OrganizationsRequireNonemptyRowsMatchingCount(int reported, int actual)
    {
        var checks = new FakeChecks();
        var data = checks.OrganizationResult.Data;
        data.PAPIErrorCode = reported;
        data.OrganizationsGetRows = actual < 0 ? null :
            Enumerable.Range(1, actual).Select(i => new OrganizationsGetRow { OrganizationID = i }).ToList();
        await AssertFailedCheck(checks, "OrganizationsGet");
    }

    [Fact]
    public async Task MissingOrganizationRecordDoesNotCountAsARow()
    {
        var checks = new FakeChecks();
        checks.OrganizationResult.Data.OrganizationsGetRows[0] = null;
        await AssertFailedCheck(checks, "OrganizationsGet");
    }

    [Theory]
    [InlineData("OrganizationsGet", 0)]
    [InlineData("OrganizationsGet", -1)]
    [InlineData("BibKeywordSearch", 0)]
    [InlineData("BibKeywordSearch", -1)]
    public async Task EveryRecordRequiresAPositiveIdentifier(string operation, int id)
    {
        var checks = new FakeChecks();
        // An empty JSON object deserializes with its integer identifier set to zero.
        if (operation == "OrganizationsGet")
            checks.OrganizationResult.Data.OrganizationsGetRows[1] = new OrganizationsGetRow { OrganizationID = id };
        else
            checks.SearchResult.Data.BibSearchRows[4] = new BibSearchRow { ControlNumber = id };

        await AssertFailedCheck(checks, operation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerNamesWithControlCharactersProduceReadablePrtgXml(bool failed)
    {
        var config = DefaultConfig.Replace("Main", @"Main\u000bLibrary").TrimEnd(']') + "," +
            DefaultConfig.Replace("Main", "Other").TrimStart('[');
        var checks = new FakeChecks { ThrowTimeout = failed };
        var xml = await Sensor(Controller(checks, () => config));
        if (failed)
        {
            Assert.Equal("1", (string)xml.Element("error"));
            Assert.Contains("Main Library - ApiVersionGet", xml.Element("text").Value);
            Assert.Empty(xml.Elements("result"));
        }
        else
        {
            Assert.Null(xml.Element("error"));
            Assert.Equal(6, xml.Elements("result").Count());
            Assert.Equal("Main Library ApiVersionGet", xml.Element("result").Element("channel").Value);
        }
    }

    [Fact]
    public async Task MissingOrganizationBodyIsAnError()
    {
        var checks = new FakeChecks();
        checks.OrganizationResult.Data = null;
        await AssertFailedCheck(checks, "OrganizationsGet");
    }

    [Theory]
    [InlineData(10, null)]
    [InlineData(0, 0)]
    [InlineData(10, 0)]
    [InlineData(10, 9)]
    [InlineData(9, 10)]
    [InlineData(0, 10)]
    public async Task SearchRequiresNonemptyRowsMatchingTheReportedPageCount(int reported, int? actual)
    {
        var checks = new FakeChecks();
        var data = checks.SearchResult.Data;
        data.PAPIErrorCode = reported;
        data.BibSearchRows = actual.HasValue ? SearchRows(actual.Value) : null;
        await AssertFailedCheck(checks, "BibKeywordSearch");
    }

    [Fact]
    public async Task ASearchPageCannotContainNullRecords()
    {
        var checks = new FakeChecks();
        checks.SearchResult.Data.BibSearchRows[4] = null;
        await AssertFailedCheck(checks, "BibKeywordSearch");
    }

    [Fact]
    public async Task MissingSearchBodyIsAnError()
    {
        var checks = new FakeChecks();
        checks.SearchResult.Data = null;
        await AssertFailedCheck(checks, "BibKeywordSearch");
    }

    [Fact]
    public async Task PageCountCannotExceedTheTotalMatches()
    {
        var checks = new FakeChecks();
        var data = checks.SearchResult.Data;
        data.TotalRecordsFound = 101;
        data.PAPIErrorCode = 102;
        data.BibSearchRows = SearchRows(102);
        await AssertFailedCheck(checks, "BibKeywordSearch");
    }

    private static List<BibSearchRow> SearchRows(int count) =>
        Enumerable.Range(1, count).Select(i => new BibSearchRow { Position = i, ControlNumber = i }).ToList();

    private static async Task AssertFailedCheck(FakeChecks checks, string operation)
    {
        var controller = Controller(checks);
        var row = await Dashboard(controller);
        Assert.False(row.State);
        Assert.Equal(operation, Assert.Single(row.Checks, check => !check.State).Name);
        var xml = await Sensor(controller);
        Assert.Equal("1", (string)xml.Element("error"));
        Assert.Contains(operation, xml.Element("text").Value);
        Assert.Empty(xml.Elements("result"));
    }

    [Fact]
    public async Task PositiveRowCountsAreSuccessfulForOrganizationAndSearchResults()
    {
        var checks = new FakeChecks();
        checks.OrganizationResult.Data.PAPIErrorCode = 2;
        checks.SearchResult.Data.TotalRecordsFound = 101;
        checks.SearchResult.Data.PAPIErrorCode = 1;
        checks.SearchResult.Data.BibSearchRows = SearchRows(1);
        var controller = Controller(checks);
        Assert.True((await Dashboard(controller)).State);
        var xml = await Sensor(controller);
        Assert.Null(xml.Element("error"));
        Assert.Equal(3, xml.Elements("result").Count());

        checks.SearchResult.Data.TotalRecordsFound = 100;
        Assert.Contains("Expected more than 100 records", (await Sensor(controller)).Element("text").Value);
    }

    [Theory]
    [InlineData("OrganizationsGet", -1)]
    [InlineData("BibKeywordSearch", -7)]
    [InlineData("ApiVersionGet", 1)]
    [InlineData("ApiKeyValidate", 1)]
    public async Task OnlyRowReturningOperationsAcceptPositiveCodes(string operation, int code)
    {
        var checks = new FakeChecks();
        switch (operation)
        {
            case "OrganizationsGet": checks.OrganizationResult.Data.PAPIErrorCode = code; break;
            case "BibKeywordSearch": checks.SearchResult.Data.PAPIErrorCode = code; break;
            case "ApiVersionGet": checks.VersionResult.Data.PAPIErrorCode = code; break;
            case "ApiKeyValidate": checks.KeyResult.Data.PAPIErrorCode = code; break;
        }
        var controller = Controller(checks);
        Assert.False((await Dashboard(controller)).State);
        var xml = await Sensor(controller);
        Assert.Equal("1", (string)xml.Element("error"));
        Assert.Contains(operation + ": Polaris error " + code, xml.Element("text").Value);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData(@"{""DisplayOrder"":""bad""}")]
    public async Task InvalidEntriesLeaveHealthyServersVisible(string badEntry)
    {
        var config = DefaultConfig.TrimEnd(']') + "," + badEntry + "]";
        int calls = 0;
        var monitor = new ServerMonitor(server =>
        {
            System.Threading.Interlocked.Increment(ref calls);
            return new FakeChecks();
        });
        var controller = new HomeController(monitor, () => ReadServers(config), _ => Task.FromResult(false),
            NullLogger<HomeController>.Instance);
        var view = Assert.IsType<ViewResult>(await controller.Index());
        var row = Assert.Single(Assert.IsType<List<PapiStatusViewModel>>(view.Model));
        Assert.Equal("Main", row.Name);
        Assert.True(row.State);
        Assert.Equal(1, calls);
        Assert.Contains("2", Assert.IsType<string>(view.ViewData["ConfigurationError"]));
        var xml = await Sensor(controller);
        Assert.Equal("1", (string)xml.Element("error"));
        Assert.Contains("2", xml.Element("text").Value);
        Assert.Empty(xml.Elements("result"));
    }

    [Fact]
    public async Task PartialScanReportsBothConfigurationAndCheckFailures()
    {
        var checks = new FakeChecks { ThrowTimeout = true };
        var sensor = await Sensor(Controller(checks, () => DefaultConfig.TrimEnd(']') + ",null,{}]"));
        Assert.Equal("1", (string)sensor.Element("error"));
        Assert.Empty(sensor.Elements("result"));
        Assert.Contains("2, 3", sensor.Element("text").Value);
        Assert.Contains("Main - ApiVersionGet", sensor.Element("text").Value);
    }

    [Fact]
    public async Task CustomServerListAlsoIsolatesInvalidEntries()
    {
        var json = "[null," + DefaultConfig.Substring(1);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
        var controller = Controller(config: () => throw new FileNotFoundException(),
            allowOverride: () => Task.FromResult(true));
        var view = Assert.IsType<ViewResult>(await controller.Index(config: encoded));
        Assert.Equal("Main", Assert.Single(Assert.IsType<List<PapiStatusViewModel>>(view.Model)).Name);
        Assert.Contains("1", Assert.IsType<string>(view.ViewData["ConfigurationError"]));
    }

    [Fact]
    public async Task RepeatedServerNamesProduceStableUniqueChannelsWithoutRenamingExistingOnes()
    {
        var checks = new FakeChecks();
        var monitor = new ServerMonitor(_ => checks);
        var servers = new[] { "Main", "Main", " main ", "Main (2)", "Other" }
            .Select(name => new PapiServer { Name = name });
        var rows = await monitor.ScanAsync(servers);
        var xml = XElement.Parse(ServerMonitor.ToSensor(rows).ToString());
        Assert.Null(xml.Element("error"));
        var names = xml.Elements("result").Select(r => r.Element("channel").Value).ToList();
        Assert.Equal(15, names.Count);
        Assert.Equal(15, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("Main ApiVersionGet", names);
        Assert.Contains("Main (2) ApiVersionGet", names);
        Assert.Contains("Other BibKeywordSearch", names);
        Assert.Equal(new[] { "Main", "Main (3)", "main (4)", "Main (2)", "Other" },
            rows.Select(row => row.Name));
        var repeated = await monitor.ScanAsync(servers);
        Assert.Equal(xml.ToString(), ServerMonitor.ToSensor(repeated).ToString());
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public async Task PrtgHonorsChannelLimitAndDashboardKeepsAllServers(int count)
    {
        string config = "[" + string.Join(",", Enumerable.Range(1, count)
            .Select(i => DefaultConfig.Trim('[', ']').Replace("Main", "Server " + i))) + "]";
        var controller = Controller(new FakeChecks(), () => config);
        var view = Assert.IsType<ViewResult>(await controller.Index());
        Assert.Equal(count, Assert.IsType<List<PapiStatusViewModel>>(view.Model).Count);
        var xml = await Sensor(controller);
        if (count == 16)
        {
            Assert.Null(xml.Element("error"));
            Assert.Equal(48, xml.Elements("result").Count());
        }
        else
        {
            Assert.Equal("1", (string)xml.Element("error"));
            Assert.Contains("50", xml.Element("text").Value);
            Assert.Empty(xml.Elements("result"));
        }
    }

    // The SDK captures IsSuccessStatusCode when it wraps the HTTP message.
    private static HttpResponse Http(HttpStatusCode status, string body = "{\"PAPIErrorCode\":0}")
    {
        using (var message = new HttpResponseMessage(status) { Content = new StringContent(body) })
            return new HttpResponse(message);
    }

    internal sealed class FakeChecks : IPolarisChecks
    {
        public bool ThrowTimeout;
        public Action BeforeSearch;
        public RestResponse<ApiResult> VersionResult = Response(new ApiResult { Version = "7.0" }, 10);
        public RestResponse<PapiResponseCommon> KeyResult = Response(new PapiResponseCommon(), 20);
        public RestResponse<OrganizationsGetResult> OrganizationResult = Response(new OrganizationsGetResult
        {
            PAPIErrorCode = 2,
            OrganizationsGetRows = new List<OrganizationsGetRow>
            {
                new OrganizationsGetRow { OrganizationID = 1 },
                new OrganizationsGetRow { OrganizationID = 2 }
            }
        }, 30);
        public RestResponse<BibSearchResult> SearchResult = Response(new BibSearchResult
        {
            TotalRecordsFound = 432,
            PAPIErrorCode = 10,
            BibSearchRows = SearchRows(10)
        }, 40);

        public IRestResponse<ApiResult> Version() => ThrowTimeout ? throw new TimeoutException() : VersionResult;
        public IRestResponse<PapiResponseCommon> Validate() => KeyResult;
        public IRestResponse<OrganizationsGetResult> Organizations() => OrganizationResult;
        public IRestResponse<BibSearchResult> Search()
        {
            BeforeSearch?.Invoke();
            return SearchResult;
        }

        private static RestResponse<T> Response<T>(T data, long elapsed) => new RestResponse<T>
        {
            Data = data, ResponseTime = elapsed,
            Response = Http(HttpStatusCode.OK)
        };
    }
}
