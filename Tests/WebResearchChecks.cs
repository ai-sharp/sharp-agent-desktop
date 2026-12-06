using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using SharpAgent.Tools;

static class WebResearchChecks
{
    internal static async Task RunAsync()
    {
        const string repository = "https://github.com/example/project";
        using var handler = new Sources();
        using var client = new HttpClient(handler);
        var overview = await WebResearch.ReadAsync(client, new(new() { ["repository"] = repository }), default);
        Require(handler.Addresses.Count == 3 && handler.Addresses.All(url => url.StartsWith("https://api.github.com/repos/example/project", StringComparison.Ordinal)) &&
            overview.Contains("Example project") && overview.Contains("src/") && overview.Contains("README content"), "metadata, root files and README come from GitHub API");
        Require(WebResearch.Sources(overview).SequenceEqual([repository, repository + "/blob/main/README.md"]), "only source links displayed for overview");
        var read = await WebResearch.ReadAsync(client, new(new()
        {
            ["repository"] = "example/project", ["paths"] = new JsonArray("src/Core.cs", "missing.txt"), ["ref"] = "feature/topic",
        }), default);
        Require(read.Contains("class Core") && read.Contains("Не найдено") &&
            handler.Addresses.Contains("https://api.github.com/repos/example/project/contents/src/Core.cs?ref=feature%2Ftopic") &&
            WebResearch.Sources(read).Contains(repository + "/blob/main/src/Core.cs"), "file reads are batched and failures are isolated");
        var search = await WebResearch.ReadAsync(client, new(new() { ["query"] = "C# dictionaries" }), default);
        Require(search.Contains("Dictionary docs") && WebResearch.Sources(search).SequenceEqual(["https://example.org/docs"]), "search extracts valid links");
        var sandbox = new ToolRegistry(new ToolContext { SandboxRoot = AppContext.BaseDirectory });
        Require((await sandbox.ExecuteAsync(WebResearch.Name, """{"query":"public query"}""", null, default)).IsError &&
            sandbox.Definitions.All(tool => (string?)tool?["function"]?["name"] != WebResearch.Name), "sandbox hides and rejects external search");
    }

    static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    internal sealed class Sources : HttpMessageHandler
    {
        internal ConcurrentBag<string> Addresses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            Addresses.Add(url.AbsoluteUri);
            var path = url.AbsolutePath.Replace("/repos/openai/codex", "/repos/example/project", StringComparison.Ordinal);
            var content = path switch
            {
                "/repos/example/project" => """{"full_name":"example/project","description":"Example project","language":"C#","default_branch":"main","html_url":"https://github.com/example/project"}""",
                "/repos/example/project/readme" => File("README content", "README.md"),
                "/repos/example/project/contents" => """[{"name":"src","type":"dir"},{"name":"README.md","type":"file"}]""",
                "/repos/example/project/contents/src/Core.cs" => File("class Core {}", "src/Core.cs"),
                "/search" when Uri.UnescapeDataString(url.Query) == "?format=rss&q=site:learn.microsoft.com CS1002" => """
                    <rss><channel><item><title>Fixture documentation</title><link>https://learn.microsoft.com/example</link></item></channel></rss>
                    """,
                "/search" => """
                    <rss><channel>
                      <item><title>Dictionary docs</title><link>https://example.org/docs</link><description>Example snippet</description></item>
                      <item><link>javascript:alert(1)</link></item>
                    </channel></rss>
                    """,
                _ => null,
            };
            return Task.FromResult(content == null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }

        static string File(string text, string path) => new JsonObject
        {
            ["type"] = "file", ["encoding"] = "base64", ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
            ["html_url"] = "https://github.com/example/project/blob/main/" + path,
        }.ToJsonString();
    }

}
