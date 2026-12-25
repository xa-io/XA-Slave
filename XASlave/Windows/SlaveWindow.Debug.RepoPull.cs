using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using XASlave.Localization;

namespace XASlave.Windows;

public partial class SlaveWindow
{
    private Task<(bool Success, string Report)>? mainRepoPullTest;
    private Task<(bool Success, string Report)>? subdomainRepoPullTest;

    private void DrawRepoPullTest()
    {
        DrawRepoEndpoint(AethertekRepoUrl, ref mainRepoPullTest);
        ImGui.Separator();
        DrawRepoEndpoint("https://repo.aethertek.io/x.json", ref subdomainRepoPullTest);
    }

    private void DrawRepoEndpoint(string url, ref Task<(bool Success, string Report)>? repoPullTest)
    {
        using var scope = Dalamud.Interface.Utility.Raii.ImRaii.PushId(url);
        var pending = repoPullTest is { IsCompleted: false };
        ImGui.BeginDisabled(pending);
        var clicked = UiNative.Button(UiLocale.Native("S0CE47F46581FE139") + "##xaAbuseRepoPull");
        ImGui.EndDisabled();
        if (clicked && !pending)
        {
            var token = workerCts.Token;
            repoPullTest = Task.Run(() => TestRepoPullAsync(url, token), token);
        }

        ImGui.SameLine();
        ImGui.TextUnformatted(url);
        if (repoPullTest is not { IsCompletedSuccessfully: true } completed)
        {
            if (repoPullTest is { IsCompleted: false })
            {
                ImGui.SameLine();
                ImGui.TextUnformatted("...");
            }
            return;
        }

        var (success, report) = completed.GetAwaiter().GetResult();
        ImGui.TextUnformatted(UiLocale.Get(success ? "S565339BC4D33D728" : "S031A8F0F659DF890"));
        ImGui.SameLine();
        if (UiNative.Button(UiLocale.Native("SE21F935F11D7E966") + "##xaAbuseRepoPullCopy"))
            ImGui.SetClipboardText(report);
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(report);
        ImGui.PopTextWrapPos();
    }

    // Keep diagnostic lines in English for support. Never include cookies, response bodies or redirect queries.
    private static async Task<(bool Success, string Report)> TestRepoPullAsync(string url, CancellationToken stop)
    {
        var timer = Stopwatch.StartNew();
        var log = new StringBuilder();
        log.AppendLine($"UTC {DateTimeOffset.UtcNow:O}");
        log.AppendLine($"GET {url}");
        var success = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
            }) { MaxResponseContentBufferSize = 4 * 1024 * 1024 };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var version = typeof(Dalamud.Plugin.IDalamudPlugin).Assembly.GetName().Version;
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Dalamud", version!.ToString()));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            log.AppendLine($"User-Agent: {request.Headers.UserAgent}");
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            log.AppendLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.StatusCode}");
            if (response.RequestMessage?.RequestUri is { } final && final.AbsoluteUri != url)
                log.AppendLine($"Redirect host: {final.Host}");
            foreach (var name in new[] { "Date", "Server", "CF-Ray", "X-Request-ID", "Retry-After", "X-Cache" })
            {
                if (response.Headers.TryGetValues(name, out var values))
                {
                    var value = string.Join(", ", values);
                    log.AppendLine($"{name}: {value[..Math.Min(value.Length, 160)]}");
                }
            }

            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            log.AppendLine($"Content: {response.Content.Headers.ContentType?.MediaType ?? "?"} ({body.Length} bytes)");
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var count = json.RootElement.GetArrayLength();
                    var named = 0;
                    foreach (var item in json.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("InternalName", out var id)
                            && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                            named++;
                    }
                    log.AppendLine($"Manifest entries: {count}, with InternalName: {named}");
                    success = count > 0 && named == count;
                }
                else
                    log.AppendLine($"Expected JSON array, got {json.RootElement.ValueKind}.");
            }
        }
        catch (OperationCanceledException)
        {
            log.AppendLine(stop.IsCancellationRequested ? "Cancelled" : "Timeout (20 s)");
        }
        catch (JsonException ex)
        {
            log.AppendLine($"Invalid JSON: line {ex.LineNumber}, byte {ex.BytePositionInLine}");
        }
        catch (Exception ex)
        {
            for (Exception? cause = ex; cause != null; cause = cause.InnerException)
            {
                log.AppendLine(cause switch
                {
                    HttpRequestException http => $"HttpRequestException: {http.HttpRequestError} {http.StatusCode}",
                    SocketException socket => $"SocketException: {socket.SocketErrorCode}",
                    _ => $"{cause.GetType().Name} (0x{cause.HResult:X8})",
                });
            }
        }

        log.Append($"Elapsed: {timer.ElapsedMilliseconds} ms");
        return (success, log.ToString());
    }
}
