using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace KeeprawMail.Examples.AiSummary;

/// <summary>
/// 示例 AI 摘要插件。它是独立进程；AI endpoint、模型和提示词只存在这里，不存在主程序里。
/// stdio 一行一个 JSON-RPC 消息；stdout 只写协议消息，诊断写 stderr 且不含正文 / 密钥。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1 || args[0] != "--stdio")
        {
            Console.Error.WriteLine("ai-summary must be started by KeeprawMail with --stdio");
            return 2;
        }
        try
        {
            await RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ai-summary fatal: " + ex.GetType().Name);
            return 1;
        }
    }

    public static async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var client = new PluginRpc(output);
        var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        while (!shutdown.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
            if (line == null) break;
            if (line.Length == 0) continue;
            JsonObject message;
            try
            {
                if (JsonNode.Parse(line) is not JsonObject parsed) continue;
                message = parsed;
            }
            catch
            {
                continue;
            }

            if (message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method))
            {
                var id = message["id"]?.DeepClone();
                if (id == null)
                {
                    if (method == "app.shutdown") shutdown.Cancel();
                    else if (method == "ui.readingButtonClicked" && message["params"] is JsonObject uiParams)
                        _ = Task.Run(() => SummarizeClickedAsync(client, uiParams, shutdown.Token), CancellationToken.None);
                    continue;
                }

                object? result = method switch
                {
                    "plugin.initialize" => new JsonObject(),
                    "host.ping" => new JsonObject(),
                    _ => null,
                };
                if (result != null)
                    await client.SendResponseAsync(id, (JsonObject)result, shutdown.Token).ConfigureAwait(false);
                else
                    await client.SendErrorAsync(id, -32601, "unknown method", shutdown.Token).ConfigureAwait(false);
            }
            else if (message["id"] != null)
            {
                client.CompleteResponse(message);
            }
        }
    }

    private static async Task SummarizeClickedAsync(PluginRpc client, JsonObject parameters, CancellationToken ct)
    {
        var panelId = parameters["panel"]?.GetValue<string>();
        if (string.IsNullOrEmpty(panelId)) panelId = "summary";
        var emailId = parameters["emailId"]?.GetValue<string>() ?? "";
        try
        {
            if (emailId.Length == 0) throw new InvalidOperationException("按钮事件没有带邮件 id。");
            await SetPanelAsync(client, panelId, new JsonArray
            {
                new JsonObject { ["type"] = "heading", ["text"] = "AI 摘要" },
                new JsonObject { ["type"] = "progress", ["text"] = "正在读取插件设置…", ["value"] = 0.1 },
            }, ct).ConfigureAwait(false);

            var settingsResponse = await client.CallAsync("settings.get", new JsonObject(), ct).ConfigureAwait(false);
            var settings = settingsResponse?["settings"] as JsonObject ?? new JsonObject();
            var endpoint = SettingText(settings, "endpoint");
            var model = SettingText(settings, "model");
            var keyIsSet = settings["apiKey"] is JsonObject key && key["isSet"]?.GetValue<bool>() == true;
            if (endpoint.Length == 0 || model.Length == 0 || !keyIsSet)
                throw new InvalidOperationException("请先在设置页填写 AI 接口地址、模型名和 API Key。");

            await SetPanelAsync(client, panelId, new JsonArray
            {
                new JsonObject { ["type"] = "heading", ["text"] = "AI 摘要" },
                new JsonObject { ["type"] = "progress", ["text"] = "正在读取当前邮件…", ["value"] = 0.25 },
            }, ct).ConfigureAwait(false);
            var mailResponse = await client.CallAsync("mail.messages.read", new JsonObject
            {
                ["id"] = emailId,
                ["format"] = "text",
            }, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("主程序没有返回邮件内容。");
            var subject = mailResponse["subject"]?.GetValue<string>() ?? "";
            var sender = mailResponse["senderName"]?.GetValue<string>() ?? mailResponse["senderAddress"]?.GetValue<string>() ?? "";
            var body = mailResponse["body"]?.GetValue<string>() ?? "";
            if (body.Length == 0) throw new InvalidOperationException("这封邮件没有可总结的纯文本正文。");
            const int maxBodyChars = 12000;
            var truncated = body.Length > maxBodyChars;
            if (truncated) body = body[..maxBodyChars];

            await SetPanelAsync(client, panelId, new JsonArray
            {
                new JsonObject { ["type"] = "heading", ["text"] = "AI 摘要" },
                new JsonObject { ["type"] = "progress", ["text"] = "正在请求你配置的 AI 接口…", ["value"] = 0.55 },
            }, ct).ConfigureAwait(false);

            var requestBody = new JsonObject
            {
                ["model"] = model,
                ["messages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = "你是邮件摘要助手。用中文分点总结邮件：核心结论、需要用户做的事、重要日期或金额。不要编造邮件里没有的信息。",
                    },
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = $"主题：{subject}\n发件人：{sender}\n\n正文：\n{body}",
                    },
                },
                ["temperature"] = 0.2,
            };
            var fetch = await client.CallAsync("network.fetch", new JsonObject
            {
                ["method"] = "POST",
                ["url"] = endpoint,
                ["headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer {{secret:apiKey}}",
                    ["Content-Type"] = "application/json",
                },
                ["body"] = requestBody.ToJsonString(),
            }, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("主程序没有返回 AI 接口结果。");
            var status = fetch["status"]?.GetValue<int>() ?? 0;
            var responseBody = fetch["body"]?.GetValue<string>() ?? "";
            if (status < 200 || status >= 300)
                throw new InvalidOperationException($"AI 接口返回 HTTP {status}。" + (responseBody.Length == 0 ? "" : " 返回开头：" + responseBody[..Math.Min(300, responseBody.Length)]));

            var summary = ExtractChatContent(responseBody) ?? throw new InvalidOperationException("AI 接口返回里找不到 choices[0].message.content。");
            if (truncated) summary += "\n\n（邮件正文过长，只发送了前 12000 个字符。）";
            await SetPanelAsync(client, panelId, new JsonArray
            {
                new JsonObject { ["type"] = "heading", ["text"] = "AI 摘要" },
                new JsonObject { ["type"] = "text", ["text"] = summary },
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            try
            {
                await SetPanelAsync(client, panelId, new JsonArray
                {
                    new JsonObject { ["type"] = "heading", ["text"] = "AI 摘要失败" },
                    new JsonObject { ["type"] = "status", ["state"] = "error", ["text"] = ex.Message },
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 宿主已经断开时，进程退出即可；stderr 不写邮件正文或密钥。
            }
        }
    }

    private static string SettingText(JsonObject settings, string key)
    {
        return settings[key] is JsonObject row ? row["value"]?.GetValue<string>() ?? "" : "";
    }

    private static string? ExtractChatContent(string responseBody)
    {
        try
        {
            if (JsonNode.Parse(responseBody) is not JsonObject root) return null;
            if (root["choices"] is not JsonArray choices || choices.Count == 0) return null;
            if (choices[0] is not JsonObject first) return null;
            if (first["message"] is not JsonObject message) return null;
            return message["content"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private static Task SetPanelAsync(PluginRpc client, string panelId, JsonArray blocks, CancellationToken ct) =>
        client.CallAsync("panel.setContent", new JsonObject
        {
            ["panelId"] = panelId,
            ["blocks"] = blocks,
        }, ct);

    private sealed class PluginRpc
    {
        private readonly Stream _output;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
        private int _nextId;

        public PluginRpc(Stream output) => _output = output;

        public async Task<JsonObject?> CallAsync(string method, JsonObject parameters, CancellationToken ct)
        {
            var id = "p-" + Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters,
            };
            await WriteAsync(request, ct).ConfigureAwait(false);
            using var registration = ct.Register(() => completion.TrySetCanceled(ct));
            var response = await completion.Task.ConfigureAwait(false);
            if (response["error"] is JsonObject error)
                throw new InvalidOperationException(error["message"]?.GetValue<string>() ?? "主程序拒绝了插件请求。");
            return response["result"] as JsonObject;
        }

        public void CompleteResponse(JsonObject response)
        {
            var id = response["id"]?.GetValue<string>();
            if (id != null && _pending.TryRemove(id, out var completion)) completion.TrySetResult(response);
        }

        public Task SendResponseAsync(JsonNode id, JsonObject result, CancellationToken ct) => WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        }, ct);

        public Task SendErrorAsync(JsonNode id, int code, string message, CancellationToken ct) => WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        }, ct);

        private async Task WriteAsync(JsonObject message, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _output.WriteAsync(bytes, ct).ConfigureAwait(false);
                await _output.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
    }
}
