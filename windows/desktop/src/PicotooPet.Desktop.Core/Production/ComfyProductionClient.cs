using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PicotooPet.Desktop.Core.Production;

/// <summary>只允许连接固定本机 ComfyUI API；不接受 UI/Core 传入 endpoint。</summary>
public sealed class ComfyProductionClient : IAsyncDisposable
{
    public static readonly Uri FixedBaseAddress = new("http://127.0.0.1:8188/", UriKind.Absolute);
    private const int MaxJsonBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly bool _preparedReadOnly;

    public ComfyProductionClient(HttpClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ownsClient = false;
        ValidateBaseAddress(_client.BaseAddress);
    }

    private ComfyProductionClient(HttpClient client, bool ownsClient, bool waitingDraft = false, bool preparedReadOnly = false)
    {
        _client = client;
        _ownsClient = ownsClient;
        _preparedReadOnly = preparedReadOnly;
        ValidateBaseAddress(_client.BaseAddress, waitingDraft);
    }

    /// <summary>创建固定 127.0.0.1:8188 客户端；没有外部 endpoint 参数。</summary>
    public static ComfyProductionClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(4),
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 2,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = FixedBaseAddress,
            Timeout = TimeSpan.FromMinutes(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PicotooPet-Windows-ComfyProduction/2.3");
        return new ComfyProductionClient(client, ownsClient: true);
    }

    // 01. Only the explicit waiting draft host uses its fixed private 8190.
    //     Keep the public 8188 constructor and all video callers unchanged.
    public static ComfyProductionClient CreateWaitingDraft()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(3), AllowAutoRedirect = false, UseProxy = false,
            MaxConnectionsPerServer = 2,
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri("http://127.0.0.1:8190/"),
            Timeout = TimeSpan.FromMinutes(20),
        };
        return new ComfyProductionClient(client, ownsClient: true, waitingDraft: true);
    }

    /// <summary>读取本地 object_info，供 preflight 验证 native node 是否存在。</summary>
    public Task<JsonObject> GetObjectInfoAsync(CancellationToken cancellationToken = default) =>
        SendJsonAsync(HttpMethod.Get, "object_info", null, cancellationToken);

    // Candidate readiness has no POST, history enumeration, view, or arbitrary URI.
    // This is the same existing fixed 8190 transport class, with a separate closed GET-only mode.
    internal static ComfyProductionClient CreatePreparedReadiness()
    {
        var handler=new SocketsHttpHandler{ConnectTimeout=TimeSpan.FromSeconds(2),
            AllowAutoRedirect=false,UseProxy=false,UseCookies=false,MaxConnectionsPerServer=1};
        var client=new HttpClient(handler,disposeHandler:true){BaseAddress=new Uri("http://127.0.0.1:8190/"),Timeout=TimeSpan.FromSeconds(5)};
        return new ComfyProductionClient(client,ownsClient:true,waitingDraft:true,preparedReadOnly:true);
    }
    internal Task<byte[]> ReadPreparedSystemStatsAsync(Action requireOwned,CancellationToken ct)
        =>ReadPreparedAsync("system_stats",requireOwned,ct);
    internal Task<byte[]> ReadPreparedQueueAsync(Action requireOwned,CancellationToken ct)
        =>ReadPreparedAsync("queue",requireOwned,ct);
    internal Task<byte[]> ReadPreparedNodeInfoAsync(string nodeClass,Action requireOwned,CancellationToken ct)
    {
        if(!PreparedDirectorGraphBinding.RequiredStockNodeClasses().Contains(nodeClass,StringComparer.Ordinal))
            throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_ROUTE_INVALID");
        return ReadPreparedAsync("object_info/"+nodeClass,requireOwned,ct);
    }
    private async Task<byte[]> ReadPreparedAsync(string route,Action requireOwned,CancellationToken ct)
    {
        if(!_preparedReadOnly)throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_ROUTE_INVALID");
        ArgumentNullException.ThrowIfNull(requireOwned);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(5));
        requireOwned();timeout.Token.ThrowIfCancellationRequested();
        using var response=await _client.GetAsync(route,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
        const int maximum=256<<10;
        if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType!="application/json"
            || response.Content.Headers.ContentLength is >maximum)
            throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_HTTP_INVALID");
        await using var stream=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var bytes=new MemoryStream();var buffer=new byte[8192];
        while(true)
        {
            var count=await stream.ReadAsync(buffer,timeout.Token).ConfigureAwait(false);if(count==0)break;
            if(bytes.Length+count>maximum)throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_HTTP_INVALID");
            bytes.Write(buffer,0,count);
        }
        requireOwned();timeout.Token.ThrowIfCancellationRequested();return bytes.ToArray();
    }
    public Task<JsonObject> GetQueueAsync(CancellationToken cancellationToken = default) =>
        SendJsonAsync(HttpMethod.Get, "queue", null, cancellationToken);

    // 01. Prove the live renderer serves the exact pinned input, not merely a
    //     local file under a guessed Desktop data root. This is GET-only.
    public async Task VerifyInputAsync(string relativePath, string expectedSha256, long expectedBytes,
        CancellationToken ct = default)
    {
        if (_preparedReadOnly)throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_ROUTE_INVALID");
        if (expectedBytes is <= 0 or > 32 * 1024 * 1024
            || expectedSha256.Length != 64 || relativePath.Contains('\\') || relativePath.Contains(':')
            || relativePath.Split('/').Any(part => part is "" or "." or ".."))
            throw new ProductionWorkerException("COMFY_LIVE_INPUT_INVALID");
        var split = relativePath.LastIndexOf('/');
        if (split < 1) throw new ProductionWorkerException("COMFY_LIVE_INPUT_INVALID");
        var route = "view?type=input&filename=" + Uri.EscapeDataString(relativePath[(split + 1)..])
            + "&subfolder=" + Uri.EscapeDataString(relativePath[..split]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await _client.GetAsync(route, HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new ProductionWorkerException("COMFY_LIVE_INPUT_MISMATCH");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            total += count;
            if (total > expectedBytes) throw new ProductionWorkerException("COMFY_LIVE_INPUT_MISMATCH");
            hash.AppendData(buffer, 0, count);
        }
        if (total != expectedBytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != expectedSha256)
            throw new ProductionWorkerException("COMFY_LIVE_INPUT_MISMATCH");
    }

    /// <summary>向固定 loopback ComfyUI 提交已经过 validator 的 API graph。</summary>
    public async Task<string> SubmitPromptAsync(
        JsonObject prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var envelope = new JsonObject { ["prompt"] = prompt.DeepClone() };
        var response = await SendJsonAsync(HttpMethod.Post, "prompt", envelope, cancellationToken)
            .ConfigureAwait(false);
        var promptId = response["prompt_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(promptId))
        {
            throw new InvalidDataException("COMFY_PROMPT_ID_MISSING");
        }
        return promptId;
    }

    /// <summary>读取单个 prompt 的本地 history；prompt id 只能来自提交响应。</summary>
    public Task<JsonObject> GetHistoryAsync(
        string promptId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(promptId) || promptId.Length > 200)
        {
            throw new ArgumentException("Comfy prompt id 无效。", nameof(promptId));
        }
        return SendJsonAsync(
            HttpMethod.Get,
            $"history/{Uri.EscapeDataString(promptId)}",
            null,
            cancellationToken);
    }

    private async Task<JsonObject> SendJsonAsync(
        HttpMethod method,
        string relativeUri,
        JsonObject? payload,
        CancellationToken cancellationToken)
    {
        if (_preparedReadOnly)throw new InvalidDataException("PREPARED_DIRECTOR_READINESS_ROUTE_INVALID");
        using var request = new HttpRequestMessage(method, relativeUri);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
        }
        using var response = await _client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // 02. Only the actual POST response with Comfy's structured
            //     all-output validation rejection establishes no enqueue.
            if (method == HttpMethod.Post && relativeUri == "prompt" && response.StatusCode == HttpStatusCode.BadRequest)
            {
                await using var rejectedStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var rejectedBody = await ReadBoundedAsync(rejectedStream, cancellationToken).ConfigureAwait(false);
                var body = rejectedBody.ToArray();
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var value = doc.RootElement;
                    if (value.ValueKind == JsonValueKind.Object && !value.TryGetProperty("prompt_id", out _)
                        && value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                        && type.GetString() == "prompt_outputs_failed_validation"
                        && value.TryGetProperty("node_errors", out var nodes) && nodes.ValueKind == JsonValueKind.Object)
                        throw new ComfyValidationRejectedException(Convert.ToHexStringLower(SHA256.HashData(body)));
                }
                catch (JsonException) { /* Other 400 responses remain uncertain. */ }
            }
            throw new HttpRequestException(
                $"COMFY_HTTP_ERROR:{(int)response.StatusCode}",
                inner: null,
                response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var bounded = await ReadBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        var node = await JsonNode.ParseAsync(bounded, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return node as JsonObject ?? throw new InvalidDataException("COMFY_JSON_ROOT_INVALID");
    }

    private static async Task<MemoryStream> ReadBoundedAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (memory.Length + read > MaxJsonBytes)
            {
                memory.Dispose();
                throw new InvalidDataException("COMFY_RESPONSE_TOO_LARGE");
            }
            memory.Write(buffer, 0, read);
        }
        memory.Position = 0;
        return memory;
    }

    private static void ValidateBaseAddress(Uri? baseAddress, bool waitingDraft = false)
    {
        if (baseAddress is null
            || !string.Equals(baseAddress.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            || !string.Equals(baseAddress.Host, "127.0.0.1", StringComparison.Ordinal)
            || baseAddress.Port != (waitingDraft ? 8190 : 8188)
            || baseAddress.AbsolutePath != "/")
        {
            throw new InvalidOperationException("COMFY_ENDPOINT_MUST_BE_LOOPBACK_127_0_0_1_8188");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}

// 03. A typed response observed synchronously from the exact /prompt call.
public sealed class ComfyValidationRejectedException(string evidenceSha256)
    : HttpRequestException("COMFY_PROMPT_VALIDATION_REJECTED", null, HttpStatusCode.BadRequest)
{
    public string EvidenceSha256 { get; } = evidenceSha256;
}
