using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// Text-only Chat Completions with Batch and Structured Outputs. GPT-6.2 verified 2026-11-27.
// Do not infer capabilities from a model prefix: new models can have different contracts.
public static class OpenAITranslationModels {
    public const string Endpoint = "/v1/chat/completions";
    public const string DefaultModel = "gpt-6-luna";
    public const int MaxCompletionTokens = 16000; // Includes reasoning tokens.

    private static readonly Dictionary<string, string[]> Models = new Dictionary<string, string[]> {
        { "gpt-6.2-astra", new[] { "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6.2-sol", new[] { "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6.1-terra", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6-luna", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6-astra", new[] { "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6.1-sol", new[] { "low", "medium", "high", "xhigh", "max" } },
        { "gpt-6-sol", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-5.6-luna", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-5.6-terra", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-5.6-sol", new[] { "none", "low", "medium", "high", "xhigh", "max" } },
        { "gpt-5.5", new[] { "none", "low", "medium", "high", "xhigh" } },
        { "gpt-5.2", new[] { "none", "low", "medium", "high", "xhigh" } }
    };

    // OpenAI deprecated these models. Keep accepting them for existing serialized settings.
    private static readonly string[] DeprecatedModels = { "gpt-4o", "gpt-4o-mini" };

    public static IEnumerable<string> ModelIds => Models.Keys;

    private static readonly Regex Placeholders = new Regex(@"\{(?:[0-9]+|[A-Za-z_][A-Za-z0-9_]*)(?:\s*,\s*-?[0-9]+)?(?::[^{}]*)?\}");

    public static bool PreservesPlaceholders(string source, string translation) {
        return Placeholders.Matches(source ?? "").Cast<Match>().Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal)
            .SequenceEqual(Placeholders.Matches(translation ?? "").Cast<Match>().Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal));
    }

    public static OpenAIJson.Request CreateRequest(string customId, string model, ReasoningEffort effort,
        string systemPrompt, string userPrompt, OpenAIJson.ResponseFormat responseFormat = null, int maxCompletionTokens = MaxCompletionTokens) {
        model = model?.Trim();
        if (string.IsNullOrEmpty(model) || !Models.TryGetValue(model, out var supportedEfforts)) {
            if (!DeprecatedModels.Contains(model))
                throw new ArgumentException($"Unsupported translation model '{model}'. Select a model from the OpenAI model picker.");
            supportedEfforts = Array.Empty<string>();
        }
        if (string.IsNullOrWhiteSpace(customId) || customId.Length > 64)
            throw new ArgumentException("Batch custom_id must contain 1–64 characters.");
        if (!Enum.IsDefined(typeof(ReasoningEffort), effort))
            throw new ArgumentException("Invalid reasoning effort.");
        int outputLimit = supportedEfforts.Length == 0 ? 16384 : 128000;
        if (maxCompletionTokens <= 0 || maxCompletionTokens > outputLimit)
            throw new ArgumentException($"Model '{model}' requires an output budget between 1 and {outputLimit} tokens (including reasoning).");
        string effortName = effort.ToString().ToLowerInvariant();
        if (supportedEfforts.Length > 0 && !supportedEfforts.Contains(effortName))
            throw new ArgumentException($"Model '{model}' does not support reasoning effort '{effortName}'. Supported: {string.Join(", ", supportedEfforts)}.");

        return OpenAIJson.CreateRequest(customId, model, supportedEfforts.Length > 0 ? "developer" : "system",
            systemPrompt, userPrompt, supportedEfforts.Length > 0 ? effortName : null, responseFormat, maxCompletionTokens);
    }

    // Only complete, non-refused text can be imported, even when partial text is valid JSON.
    public static bool TryReadText(OpenAIJson.BatchResult result, out string text, out string error) {
        text = null;
        error = null;
        var response = result.response;
        var body = response?.body;
        if (result.error != null || response?.status_code != 200 || body == null || body.error != null) {
            error = DescribeApiFailure(result.error ?? body?.error, response?.status_code);
            return false;
        }
        var choice = body.choices?.FirstOrDefault();
        var message = choice?.message;
        string refusal = message?.refusal;
        if (!string.IsNullOrEmpty(refusal)) {
            error = $"The model declined the translation. Review the source text or translate it manually.\n{refusal}";
            return false;
        }
        string finishReason = choice?.finish_reason;
        if (finishReason != "stop") {
            switch (finishReason) {
                case "length":
                    error = "Incomplete response (length). The model reached Max Completion Tokens. Increase that setting or lower reasoning effort if supported, then resubmit the missing translation.";
                    break;
                case "content_filter":
                    error = "OpenAI's content filter stopped the translation. Review the source text or translate it manually.";
                    break;
                default:
                    error = $"Incomplete response ({finishReason ?? "missing finish reason"}). Retry the affected translation. If it keeps failing, check the model settings and request details.";
                    break;
            }
            return false;
        }
        var content = message?.content;
        if (string.IsNullOrWhiteSpace(content)) {
            error = "OpenAI returned no translation text. Retry the affected translation.";
            return false;
        }
        text = content;
        return true;
    }

    private static string DescribeApiFailure(OpenAIJson.Error error, int? status) {
        string guidance;
        if (status >= 500 && status < 600) {
            guidance = "OpenAI reported a server-side error. Wait briefly and resubmit the affected translation with the same settings. If it keeps failing, share the batch ID and any OpenAI request ID with OpenAI Support.";
        } else if (error?.code == "batch_expired") {
            guidance = "The batch expired before this request could run. Resubmit the missing translation in a new batch.";
        } else if (status == 429) {
            guidance = "Check the API message for a rate or quota limit. Wait before retrying a rate-limited request, or resolve a quota or billing limit before resubmitting.";
        } else if (status >= 400 && status < 500) {
            guidance = "OpenAI rejected the request. Review the API message and correct the reported issue before resubmitting.";
        } else {
            guidance = "OpenAI did not return a usable result for this request. Review the batch status and any API message before resubmitting.";
        }
        return string.IsNullOrEmpty(error?.message) ? guidance : $"{guidance}\n{error.message}";
    }
}
