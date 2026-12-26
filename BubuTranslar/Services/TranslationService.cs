using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

public class TranslationResult
{
    public string FullText { get; set; } = string.Empty;
    public double ElapsedSeconds { get; set; }
    public int TokenCount { get; set; }
    public double TokensPerSecond => ElapsedSeconds > 0 ? TokenCount / ElapsedSeconds : 0;
}

public class TranslationService
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromMinutes(3) };

    public async IAsyncEnumerable<string> TranslateStreamAsync(
        string prompt,
        TranslationConfig config,
        [EnumeratorCancellation] CancellationToken ct = default,
        ModelInfo? model = null)
    {
        string endpoint = $"http://127.0.0.1:{config.BackendPort}/v1/chat/completions";
        bool isMoe30B = model?.FileName.Contains("30B", StringComparison.OrdinalIgnoreCase) == true;

        var payload = new
        {
            messages = new[]
            {
                new { role = "user", content = prompt }
            },
            temperature = config.Temperature,
            top_p = isMoe30B ? 1.0 : 0.6,
            top_k = isMoe30B ? 0 : config.TopK,
            repeat_penalty = isMoe30B ? 1.0 : 1.05,
            stream = true
        };

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith("data: "))
            {
                string data = line[6..].Trim();
                if (data == "[DONE]") break;

                string? deltaText = ExtractDeltaContent(data);
                if (!string.IsNullOrEmpty(deltaText))
                {
                    yield return deltaText;
                }
            }
        }
    }

    private static string? ExtractDeltaContent(string jsonChunk)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonChunk);
            var root = doc.RootElement;
            if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta))
                {
                    if (delta.TryGetProperty("content", out var content))
                    {
                        return content.GetString();
                    }
                }
            }
        }
        catch { }

        return null;
    }
}
