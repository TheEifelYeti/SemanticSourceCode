using Microsoft.Extensions.Logging.Abstractions;
using SemanticSourceCode.Services;
using Xunit;

namespace SemanticSourceCode.Tests.Services;

public class RestTests
{
    private static async Task<RestSite[]> Scan(string code, string? json = null, string? xml = null)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "Sample.cs"), code);
            if (json != null) await File.WriteAllTextAsync(Path.Combine(root.FullName, "appsettings.json"), json);
            if (xml != null) await File.WriteAllTextAsync(Path.Combine(root.FullName, "web.config"), xml);
            var sites = new List<ReferenceSite>();
            await new CodeAnalyzer(NullLogger<CodeAnalyzer>.Instance).ScanAsync(root.FullName, "*.cs", sites);
            return sites.SelectMany(s => s.Rest ?? []).ToArray();
        }
        finally { root.Delete(true); }
    }

    private const string Api = """
        [Route("api/[controller]")]
        class OrdersController {
            [HttpGet("{id:int}")] public void Get(int id) {}
            [HttpPost("{id:int}")] public void Save(int id) {}
        }
        """;

    [Fact]
    public async Task MapsByVerbAndRouteWithConstraints()
    {
        var calls = await Scan("""
            class Client { void Run(System.Net.Http.HttpClient c, string url) {
                c.GetAsync("https://example.invalid/api/orders/3?q=1");
                c.PostAsync("api/orders/3", null);
                c.GetAsync("api/orders/wrong");
                c.GetAsync(url);
            }}
            """ + Api);
        Assert.Equal(4, calls.Length);
        Assert.Equal("M:OrdersController.Get(System.Int32)", calls[0].Action);
        Assert.Equal("M:OrdersController.Save(System.Int32)", calls[1].Action);
        Assert.Null(calls[2].Target);
        Assert.Null(calls[3].Target);
    }

    [Fact]
    public async Task LegacyWebApiAndWebClientUseWebConfig()
    {
        var calls = await Scan("""
            [RoutePrefix("v1")] class LegacyController : ApiController {
                [HttpGet, Route("data")] public void Read() {}
            }
            class Client { void Run(System.Net.WebClient c) {
                c.DownloadString(ConfigurationManager.AppSettings["Api"] + "/data");
            }}
            """, xml: """<configuration><appSettings><add key="Api" value="https://example.invalid/v1"/></appSettings></configuration>""");
        Assert.Equal("T:LegacyController", Assert.Single(calls).Target);
    }

    [Fact]
    public async Task ResolvesBaseAddressFromNestedSettings()
    {
        var calls = await Scan("""
            class Client { void Run(System.Net.Http.HttpClient c) {
                c.BaseAddress = new System.Uri(_configuration["Remote:Base"]);
                c.GetAsync("orders/42");
            }}
            """ + Api, """{"Remote":{"Base":"https://example.invalid/api/"}}""");
        Assert.Equal("T:OrdersController", Assert.Single(calls).Target);
    }

    [Fact]
    public async Task RestSharpInlineRequestNeedsNoInstalledClient()
    {
        var calls = await Scan("""
            using RestSharp;
            class Client { void Run(RestClient c) {
                c.ExecuteAsync(new RestRequest("api/orders/1", Method.Post));
            }}
            """ + Api);
        Assert.Equal("M:OrdersController.Save(System.Int32)", Assert.Single(calls).Action);
    }

    [Fact]
    public async Task AmbiguityAndUnrelatedCalls()
    {
        var calls = await Scan("""
            class OtherController { [HttpGet("api/orders/{n}")] public void Read() {} }
            class Client { void GetAsync(string url) {} void Run(System.Net.Http.HttpClient c) {
                this.GetAsync("api/orders/1");
                c.GetAsync("api/orders/1");
            }}
            """ + Api);
        Assert.Null(Assert.Single(calls).Target);
    }

    [Fact]
    public async Task InterpolatedSegmentsOnlyMatchParameters()
    {
        var calls = await Scan("""
            class Client { void Run(System.Net.Http.HttpClient c, int id, string name) {
                c.GetAsync($"api/orders/{id}");
                c.GetAsync($"api/{name}/9");
            }}
            """ + Api);
        Assert.Equal("T:OrdersController", calls[0].Target);
        Assert.Null(calls[1].Target);
    }

    [Fact]
    public async Task InvalidConfigLeavesCallUnresolved()
    {
        var calls = await Scan("""
            class Client { void Run(System.Net.Http.HttpClient c) {
                c.GetAsync(_config["Orders"]);
            }}
            """ + Api, "{");
        Assert.Null(Assert.Single(calls).Target);
    }
}
