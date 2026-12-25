using Muesli.Windows.Services;

namespace Muesli.Windows.Core.Insights;

public sealed record DictationModelRoute(string Name, string? Route)
{
    public string Id => $"{Route}|{Name}";

    public static DictationModelRoute For(string modelProfile)
    {
        var separator = modelProfile.IndexOf(':');
        var model = modelProfile[(separator + 1)..];
        return (separator < 0 ? "" : modelProfile[..separator]) switch
        {
            "openai-realtime" => new(model, $"OpenAI · {OpenAIRealtimeProtocol.Endpoint.Host}"),
            "gemini-stt" => new(model, $"Gemini · {GeminiTranscriptionClient.EndpointFor(model).Host}"),
            "openrouter-stt" => new(model, $"OpenRouter · {OpenRouterTranscriptionClient.Endpoint.Host}"),
            _ => Local(TranscriptionModelCatalog.DisplayNameFor(modelProfile))
        };
    }

    private static DictationModelRoute Local(string name)
    {
        var kind = TranscriptionModelCatalog.Models.FirstOrDefault(model => model.DisplayName == name)?.Kind;
        var engine = kind switch
        {
            NativeAsrModelKind.Parakeet or NativeAsrModelKind.ParakeetTransducer => "Parakeet",
            NativeAsrModelKind.Whisper => "Whisper",
            NativeAsrModelKind.SenseVoice => "SenseVoice",
            NativeAsrModelKind.Qwen3Asr => "Qwen3 ASR",
            NativeAsrModelKind.CohereTranscribe or NativeAsrModelKind.CohereNano or NativeAsrModelKind.CohereTranscribe2 => "Cohere",
            NativeAsrModelKind.Bodhan => "Bodhan",
            _ => name.StartsWith("Whisper ", StringComparison.Ordinal) ? "Whisper" : null
        };
        return new(name, engine is null ? null : $"On-device · {engine}");
    }
}
