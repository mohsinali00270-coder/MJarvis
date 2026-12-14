using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Jarvis.Tests;

public class TextChunkerTests
{
    [Fact]
    public void Pdf_page_markers_and_headings_become_locations()
    {
        var text = "--- page 1 ---\n# Motor drivers\nThe L298N is an H-bridge.\n\n--- page 2 ---\n## Wiring\nConnect ENA to a PWM pin.\n";
        var chunks = TextChunker.Chunk(text, "datasheet.pdf");
        Assert.Contains(chunks, c => c.Location == "page 1 · § Motor drivers" && c.Text.Contains("H-bridge"));
        Assert.Contains(chunks, c => c.Location == "page 2 · § Wiring" && c.Text.Contains("ENA"));
    }

    [Fact]
    public void Long_text_is_split_near_the_target_with_sentence_overlap()
    {
        var sentences = Enumerable.Range(1, 120).Select(i => $"Sentence number {i} explains part {i} of the design.");
        var text = string.Join(" ", sentences.Take(60)) + "\n\n" + string.Join(" ", sentences.Skip(60));
        var chunks = TextChunker.Chunk(text, "notes.md", target: 600, overlap: 120);
        Assert.True(chunks.Count >= 6);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 600 + 200, $"chunk of {c.Text.Length}"));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ordinal));
        // Every sentence survives, and neighbouring chunks share text.
        foreach (var i in new[] { 1, 60, 61, 120 }) Assert.Contains(chunks, c => c.Text.Contains($"Sentence number {i} explains"));
        var overlapping = chunks.Zip(chunks.Skip(1)).Count(p => p.First.Text.Split(". ").Last().Length > 5 && p.Second.Text.Contains(p.First.Text.Split(". ").Last().TrimEnd('.')));
        Assert.True(overlapping > 0);
    }

    [Fact]
    public void Code_is_chunked_by_line_ranges()
    {
        var code = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"    var x{i} = Compute({i}); // line {i}"));
        var chunks = TextChunker.Chunk(code, "src/Calc.cs", target: 1200);
        Assert.StartsWith("lines 1–", chunks[0].Location);
        Assert.Contains("line 1", chunks[0].Text);
        Assert.EndsWith("–200", chunks[^1].Location);
    }

    [Fact]
    public void Empty_text_has_no_chunks() => Assert.Empty(TextChunker.Chunk("  \n ", "a.md"));
}

public class SearchPrimitivesTests
{
    [Fact]
    public void Bm25_ranks_the_relevant_passage_first_and_stems_plurals()
    {
        var idx = new Bm25Index();
        idx.Add("The ESP32 has two cores and Wi-Fi.");
        idx.Add("Battery prices for 18650 cells went up this year.");
        idx.Add("PID tuning for line followers.");
        var hits = idx.Search("what is the price of a battery cell", 3);
        Assert.Equal(1, hits[0].Index);
        Assert.DoesNotContain(hits, h => h.Index == 0);
    }

    [Fact]
    public void Tokenizer_handles_non_latin_text()
    {
        var tokens = Bm25Index.Tokenize("موٹر ڈرائیور L298N");
        Assert.Contains("موٹر", tokens);
        Assert.Contains("l298n", tokens);
    }

    [Fact]
    public void Vectors_round_trip_and_cosine()
    {
        var v = Vectors.Normalize([3f, 4f]);
        Assert.Equal(0.6f, v[0], 3);
        Assert.Equal(v, Vectors.FromBytes(Vectors.ToBytes(v)));
        Assert.Equal(1f, Vectors.Dot(v, v), 3);
        var big = Vectors.Normalize(Enumerable.Range(0, 768).Select(i => (float)Math.Sin(i)).ToArray());
        Assert.Equal(1f, Vectors.Dot(big, big), 3);
        Assert.Equal(0f, Vectors.Dot([1f, 0f], [1f, 0f, 0f]));
    }
}

public class EmbeddingRouterTests
{
    private static (ModelRouter Router, FakeLlmClient Client, FakeCatalog Catalog) Make(params string[] route)
    {
        var client = new FakeLlmClient();
        var catalog = new FakeCatalog();
        var options = new JarvisOptions();
        options.Routing.Routes["Embed"] = route.ToList();
        var router = new ModelRouter(catalog, client, new UsageTracker(new FakeTimeProvider()), new StaticOptions(options), NullLogger<ModelRouter>.Instance);
        return (router, client, catalog);
    }

    [Fact]
    public async Task Fails_over_respects_private_mode_and_batches_inputs()
    {
        var (router, client, catalog) = Make("cloud:text-embedding", "local:nomic-embed-text");
        catalog.Add("cloud").Add("local", isLocal: true, hasKey: false);
        client.Embeddings["local"] = inputs => inputs.Select(i => new float[] { i.Length, 1 }).ToArray();

        var r = await router.EmbedAsync(new EmbeddingRequest { Inputs = Enumerable.Range(0, 70).Select(i => new string('x', i)).ToList() });
        Assert.Equal("local:nomic-embed-text", r.Model);
        Assert.Equal(70, r.Vectors.Count);
        Assert.Equal(69f, r.Vectors[69][0]);
        Assert.Contains("embed:cloud:text-embedding", client.Calls);
        Assert.Equal([32, 32, 32, 6], client.EmbedBatchSizes); // the failed cloud attempt's first batch, then 32+32+6 locally

        client.Calls.Clear();
        await router.EmbedAsync(new EmbeddingRequest { Inputs = ["a"], PrivateMode = true });
        Assert.DoesNotContain(client.Calls, c => c.Contains("cloud"));
    }

    [Fact]
    public async Task Pinned_model_is_used_for_queries()
    {
        var (router, client, catalog) = Make("a:m1");
        catalog.Add("a").Add("b");
        client.Embeddings["b"] = inputs => inputs.Select(_ => new float[] { 1 }).ToArray();
        var r = await router.EmbedAsync(new EmbeddingRequest { Inputs = ["q"], RouteOverride = ["b:m2"] });
        Assert.Equal("b:m2", r.Model);
        await Assert.ThrowsAsync<AllProvidersFailedException>(() => router.EmbedAsync(new EmbeddingRequest { Inputs = ["q"] }));
    }

    private sealed class StaticOptions(JarvisOptions v) : IOptionsMonitor<JarvisOptions>
    {
        public JarvisOptions CurrentValue => v;
        public JarvisOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<JarvisOptions, string?> listener) => null;
    }
}

public class EmbeddingClientTests
{
    private sealed class Stub(string body) : HttpMessageHandler
    {
        public string? Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, false);
    }

    [Fact]
    public async Task Parses_embeddings_in_input_order()
    {
        var stub = new Stub("""{"data":[{"index":1,"embedding":[0.5,0.5]},{"index":0,"embedding":[1,0]}]}""");
        var client = new OpenAiCompatibleClient(new Factory(stub));
        var r = await client.EmbedAsync(new ProviderEndpoint("ollama", "http://x/v1", null, TimeSpan.FromSeconds(5)), "nomic-embed-text", ["first", "second"]);
        Assert.Equal([1f, 0f], r[0]);
        Assert.Equal([0.5f, 0.5f], r[1]);
        var sent = JsonNode.Parse(stub.Sent!)!;
        Assert.Equal("nomic-embed-text", sent["model"]!.GetValue<string>());
        Assert.Equal(2, sent["input"]!.AsArray().Count);
    }

    [Fact]
    public void Images_are_sent_as_content_parts()
    {
        var body = JsonNode.Parse(OpenAiCompatibleClient.BuildBody("vision", new LlmRequest
        {
            Messages = [new LlmMessage("user", "What is this?") { Images = ["data:image/png;base64,AAAA"] }],
        }, false))!;
        var content = body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,AAAA", content[1]!["image_url"]!["url"]!.GetValue<string>());
    }
}

public class MemoryRuleTests
{
    [Theory]
    [InlineData("/remember I prefer Urdu replies", "remember", "I prefer Urdu replies")]
    [InlineData("Remember that my manager is Sara.", "remember", "my manager is Sara")]
    [InlineData("remember: deadline is Friday", "remember", "deadline is Friday")]
    [InlineData("/forget my old address", "forget", "my old address")]
    [InlineData("forget that I use Windows", "forget", "I use Windows")]
    public void Commands_are_recognised(string text, string command, string rest)
    {
        var parsed = MemoryService.ParseCommand(text);
        Assert.Equal((command, rest), parsed);
    }

    [Theory]
    [InlineData("Do you remember the capital of France?")]
    [InlineData("/remember")]
    [InlineData("How do I make the ESP32 forget Wi-Fi credentials?")]
    public void Ordinary_messages_are_not_commands(string text) => Assert.Null(MemoryService.ParseCommand(text));

    [Theory]
    [InlineData("My password is hunter2", true)]
    [InlineData("Card 4111111111111111", true)]
    [InlineData("User's API key is sk-123", true)]
    [InlineData("Prefers dark mode.", false)]
    public void Sensitive_facts_are_detected(string fact, bool sensitive) => Assert.Equal(sensitive, MemoryService.LooksSensitive(fact));

    [Fact]
    public void Near_duplicates_are_detected()
    {
        Assert.True(MemoryService.Similarity("Prefers answers in Urdu.", "Prefers short answers in Urdu.") >= 0.6);
        Assert.True(MemoryService.Similarity("Works at Contoso.", "Has a daughter named Aisha.") < 0.2);
    }
}
