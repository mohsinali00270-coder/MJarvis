using System.Runtime.CompilerServices;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Tests;

/// <summary>Scripted LLM client: each provider name maps to a behaviour.</summary>
internal sealed class FakeLlmClient : ILlmClient
{
    public Dictionary<string, Func<string, IAsyncEnumerable<LlmChunk>>> Behaviours { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Calls { get; } = [];

    public IAsyncEnumerable<LlmChunk> StreamAsync(ProviderEndpoint endpoint, string model, LlmRequest request, CancellationToken ct = default)
    {
        Calls.Add($"{endpoint.Name}:{model}");
        return Behaviours.TryGetValue(endpoint.Name, out var b) ? b(model) : Fail(new LlmException(LlmErrorKind.Transient, "no behaviour"));
    }

    /// <summary>Embedding behaviour per provider; default: fail as transient.</summary>
    public Dictionary<string, Func<IReadOnlyList<string>, float[][]>> Embeddings { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<int> EmbedBatchSizes { get; } = [];

    public Task<float[][]> EmbedAsync(ProviderEndpoint endpoint, string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        Calls.Add($"embed:{endpoint.Name}:{model}");
        EmbedBatchSizes.Add(inputs.Count);
        return Embeddings.TryGetValue(endpoint.Name, out var f)
            ? Task.FromResult(f(inputs))
            : Task.FromException<float[][]>(new LlmException(LlmErrorKind.Transient, "no embeddings"));
    }

    public static async IAsyncEnumerable<LlmChunk> Reply(params string[] parts)
    {
        foreach (var p in parts)
        {
            await Task.Yield();
            yield return new LlmChunk(p);
        }
        yield return new LlmChunk("", IsFinal: true, PromptTokens: 10, CompletionTokens: 5);
    }

    public static async IAsyncEnumerable<LlmChunk> Fail(Exception ex)
    {
        await Task.Yield();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    public static async IAsyncEnumerable<LlmChunk> FailAfter(string first, Exception ex)
    {
        await Task.Yield();
        yield return new LlmChunk(first);
        throw ex;
    }
}

internal sealed class FakeCatalog : IProviderCatalog
{
    public Dictionary<string, ResolvedProvider> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public FakeCatalog Add(string name, bool isLocal = false, bool hasKey = true, bool enabled = true, ProviderLimits? limits = null)
    {
        Providers[name] = new ResolvedProvider(name, enabled, isLocal, false, hasKey, hasKey ? "test" : "none",
            limits ?? new ProviderLimits(), new ProviderEndpoint(name, $"http://{name}", hasKey ? "key" : null, TimeSpan.FromSeconds(5)), null);
        return this;
    }

    public Task<IReadOnlyDictionary<string, ResolvedProvider>> GetAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, ResolvedProvider>>(Providers);

    public void Invalidate() { }
}

/// <summary>Router stand-in for chat tests.</summary>
internal sealed class FakeRouter(Func<LlmRequest, IAsyncEnumerable<RoutedChunk>> impl) : IModelRouter
{
    public List<LlmRequest> Requests { get; } = [];

    public IAsyncEnumerable<RoutedChunk> StreamAsync(LlmRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return impl(request);
    }

    public static async IAsyncEnumerable<RoutedChunk> Text(string text, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var word in text.Split(' '))
        {
            await Task.Yield();
            yield return new RoutedChunk("fake", "m1", new LlmChunk(word + " "));
        }
        yield return new RoutedChunk("fake", "m1", new LlmChunk("", true, 3, 7));
    }
}
