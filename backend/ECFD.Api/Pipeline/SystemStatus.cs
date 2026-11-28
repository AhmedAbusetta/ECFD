using System;
using System.Collections.Generic;
using ECFD.Infrastructure.MLClients;

namespace ECFD.Api.Pipeline;

/// <summary>
/// Which engines this backend is really running with. Printed at startup and shown on the dashboard, so nobody
/// mistakes the demo word-list stub, or a backend whose AI analyst is not connected, for the real ECFD.
/// </summary>
public record SystemStatus(
    string Mode,          // "REAL", "RULES_ONLY" or "DEMO"
    string SpeechToText,
    string Rules,
    string Analyst,
    string VoiceCheck,
    string Telephony,
    IReadOnlyList<string> Warnings)
{
    public static SystemStatus From(MlServicesOptions ml, bool telephonyOn)
    {
        bool analystOn = !ml.UseMocks && !string.IsNullOrWhiteSpace(ml.AnalystUrl);
        bool voiceOn = !ml.UseMocks && !string.IsNullOrWhiteSpace(ml.AntiSpoofUrl);
        var warnings = new List<string>();
        string mode;
        if (ml.UseMocks)
        {
            mode = "DEMO";
            warnings.Add("DEMO MODE: speech-to-text returns fake text and the rules are a fixed word list. " +
                         "The AI analyst is off. This is not ECFD's AI; do not judge detection quality in this mode.");
        }
        else if (!analystOn)
        {
            mode = "RULES_ONLY";
            warnings.Add("AI analyst OFF (MlServices:AnalystUrl is empty): only the instant rules run, so negated or " +
                         "harmless sentences cannot be corrected. Set AnalystUrl in appsettings.Local.json.");
        }
        else
        {
            mode = "REAL";
        }
        if (!ml.UseMocks && !voiceOn)
        {
            warnings.Add("Voice check OFF (MlServices:AntiSpoofUrl is empty): no cloned-voice evidence.");
        }

        return new SystemStatus(
            mode,
            ml.UseMocks ? "MOCK (fake text)" : Host(ml.AsrUrl),
            ml.UseMocks ? "MOCK (fixed word list)" : "Rule service " + Host(ml.NlpUrl),
            analystOn ? "ON " + Host(ml.AnalystUrl) : "OFF",
            voiceOn ? "ON" : "OFF",
            telephonyOn ? "ON (Asterisk)" : "OFF (simulated calls only)",
            warnings);
    }

    /// <summary>Only the host and port: the private Modal URLs are never shown in full.</summary>
    private static string Host(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
            ? (u.IsLoopback ? u.Authority : u.Host.Split('.')[0].Split("--")[^1] + " (remote)")
            : "not set";

    /// <summary>The model ECFD was evaluated with; any other model is allowed but flagged.</summary>
    public const string EvaluatedModelFamily = "claude";

    public string Summary() =>
        $"Mode {Mode} | speech-to-text {SpeechToText} | rules {Rules} | AI analyst {Analyst} | voice check {VoiceCheck} | telephony {Telephony}";
}

/// <summary>A live look at the AI analyst service: is it answering, does it have a working model, which one.</summary>
public sealed record AnalystCheck(bool? Healthy, string? Model, string? Provider, IReadOnlyList<string> Warnings)
{
    public static async System.Threading.Tasks.Task<AnalystCheck> RunAsync(SystemStatus status, MlServicesOptions ml,
        System.Net.Http.HttpClient http, System.Threading.CancellationToken ct)
    {
        if (status.Mode == "DEMO" || string.IsNullOrWhiteSpace(ml.AnalystUrl))
        {
            return new AnalystCheck(null, null, null, Array.Empty<string>());
        }
        try
        {
            http.Timeout = TimeSpan.FromSeconds(2);
            using var doc = System.Text.Json.JsonDocument.Parse(
                await http.GetStringAsync(ml.AnalystUrl!.TrimEnd('/') + "/health", ct));
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            bool healthy = Str("status") == "HEALTHY";
            string? model = Str("model"), provider = Str("provider");
            var warnings = new List<string>();
            if (!healthy)
            {
                warnings.Add($"AI analyst NOT WORKING: {Str("error") ?? "no model loaded"}. Check LLM_PROVIDER and its API key in .env, then restart the analyst. Until then only the rules run.");
            }
            else if (model == null || !model.Contains(SystemStatus.EvaluatedModelFamily, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"AI analyst model is {model ?? "unknown"} ({provider}), not Claude Sonnet, the model ECFD was evaluated with. Results may be weaker; set LLM_PROVIDER=anthropic in .env for real tests.");
            }
            return new AnalystCheck(healthy, model, provider, warnings);
        }
        catch (Exception)
        {
            return new AnalystCheck(false, null, null, new[]
            {
                "AI analyst NOT REACHABLE at " + ml.AnalystUrl + ": start it (uvicorn on port 8003). Until then only the rules run.",
            });
        }
    }

    public string Describe(string configured) =>
        Healthy switch
        {
            true => $"ON {Model} ({Provider})",
            false => "NOT WORKING",
            null => configured,
        };
}
