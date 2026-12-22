using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebrum.Core.Config;

namespace Cerebrum.Core.Audio;

/// <summary>
/// Result of a single Gemini Live API (<c>BidiGenerateContent</c>) voice turn.
/// </summary>
public sealed record GeminiLiveTurnResult(
    string? InputTranscript,
    string? OutputTranscript,
    byte[]? OutputWavBytes);

/// <summary>
/// Zero-dependency WebSocket client for Google Gemini Live API (<c>BidiGenerateContent</c>).
/// Sends raw 16 kHz / 16-bit / mono PCM audio (or text) and receives native 24 kHz PCM audio
/// wrapped as RIFF/WAVE plus input/output transcriptions.
/// </summary>
public sealed class GeminiLiveClient
{
    public const string DefaultEndpointBase =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    public const string DefaultModel = "gemini-4-live";
    private const int InputSampleRate = 16000;
    private const int OutputSampleRate = 24000;
    private const int AudioChunkBytes = 16000 * 2 / 5; // 200ms @ 16kHz 16-bit mono

    // Curated natural Gemini prebuilt studio voices (https://ai.google.dev/gemini-api/docs/speech-generation#voices)
    private static readonly string[] MaleVoicePool =
    {
        "Charon", "Orus", "Iapetus", "Algieba", "Algenib", "Rasalgethi",
        "Alnilam", "Schedar", "Gacrux", "Achird", "Zubenelgenubi",
        "Sadaltager", "Umbriel", "Puck"
    };

    private static readonly string[] ElderMaleVoicePool =
    {
        "Orus", "Algenib", "Gacrux", "Charon", "Rasalgethi", "Sadaltager"
    };

    private static readonly string[] FemaleVoicePool =
    {
        "Kore", "Aoede", "Callirrhoe", "Autonoe", "Despina", "Erinome",
        "Laomedeia", "Achernar", "Vindemiatrix", "Sulafat", "Leda", "Zephyr"
    };

    private static readonly string[] YoungFemaleVoicePool =
    {
        "Leda", "Zephyr", "Aoede", "Laomedeia", "Achernar"
    };

    public static string MapVoiceForNpc(string? gender, int? age, string configuredMale, string configuredFemale)
        => MapVoiceForNpc(npcId: null, displayName: null, gender, age, configuredMale, configuredFemale);

    /// <summary>
    /// Deterministically assigns a natural Gemini prebuilt voice to a specific NPC based on
    /// gender, age, and a stable FNV-1a hash of <paramref name="npcId"/> (or <paramref name="displayName"/>).
    /// </summary>
    public static string MapVoiceForNpc(
        string? npcId,
        string? displayName,
        string? gender,
        int? age,
        string configuredMale,
        string configuredFemale)
    {
        bool isFemale = IsLikelyFemale(gender, displayName);
        string seed = !string.IsNullOrWhiteSpace(npcId)
            ? npcId.Trim()
            : (!string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : string.Empty);

        if (string.IsNullOrEmpty(seed))
        {
            if (isFemale)
            {
                return string.IsNullOrWhiteSpace(configuredFemale) ? "Kore" : configuredFemale.Trim();
            }

            return age is >= 55
                ? "Orus"
                : (string.IsNullOrWhiteSpace(configuredMale) ? "Charon" : configuredMale.Trim());
        }

        uint hash = ComputeFnv1a(seed.ToLowerInvariant());
        if (isFemale)
        {
            string[] pool = age is > 0 and <= 24 ? YoungFemaleVoicePool : FemaleVoicePool;
            return pool[hash % (uint)pool.Length];
        }
        else
        {
            string[] pool = age is >= 55 ? ElderMaleVoicePool : MaleVoicePool;
            return pool[hash % (uint)pool.Length];
        }
    }

    private static bool IsLikelyFemale(string? gender, string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(gender))
        {
            if (gender.Contains("female", StringComparison.OrdinalIgnoreCase) ||
                gender.Contains("жен", StringComparison.OrdinalIgnoreCase) ||
                gender.Equals("f", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (gender.Contains("male", StringComparison.OrdinalIgnoreCase) ||
                gender.Contains("муж", StringComparison.OrdinalIgnoreCase) ||
                gender.Equals("m", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Fallback when game doesn't report gender: Slavic/Russian female first names usually end with -a / -а / -я.
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string trimmed = displayName.Trim();
            int spaceIdx = trimmed.IndexOf(' ');
            string firstName = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
            if (firstName.Length >= 3)
            {
                char last = char.ToLowerInvariant(firstName[^1]);
                if (last is 'a' or 'а' or 'я')
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static uint ComputeFnv1a(string text)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        uint hash = offsetBasis;
        foreach (char ch in text)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash;
    }

    public async Task<GeminiLiveTurnResult> SendAudioTurnAsync(
        byte[] wavAudio,
        string systemInstruction,
        string voiceName,
        CerebrumConfig config,
        CancellationToken cancellationToken = default,
        Action<byte[]>? onPcmChunk = null)
    {
        byte[] pcm16 = ExtractPcm16FromWav(wavAudio);
        if (pcm16.Length == 0)
        {
            throw new InvalidOperationException("Recorded WAV contains no PCM audio payload.");
        }

        return await ExecuteTurnAsync(
            systemInstruction,
            voiceName,
            config,
            async (ws, ct) =>
            {
                for (int offset = 0; offset < pcm16.Length; offset += AudioChunkBytes)
                {
                    int len = Math.Min(AudioChunkBytes, pcm16.Length - offset);
                    string b64 = Convert.ToBase64String(pcm16, offset, len);
                    var msg = new JsonObject
                    {
                        ["realtimeInput"] = new JsonObject
                        {
                            ["audio"] = new JsonObject
                            {
                                ["data"] = b64,
                                ["mimeType"] = $"audio/pcm;rate={InputSampleRate}"
                            }
                        }
                    };
                    await SendJsonAsync(ws, msg, ct).ConfigureAwait(false);
                }

                // Signal end of spoken input so the server finalizes promptly.
                var endMsg = new JsonObject
                {
                    ["realtimeInput"] = new JsonObject
                    {
                        ["audioStreamEnd"] = true
                    }
                };
                await SendJsonAsync(ws, endMsg, ct).ConfigureAwait(false);
            },
            cancellationToken,
            onPcmChunk).ConfigureAwait(false);
    }

    public async Task<GeminiLiveTurnResult> SendTextTurnAsync(
        string text,
        string systemInstruction,
        string voiceName,
        CerebrumConfig config,
        CancellationToken cancellationToken = default,
        Action<byte[]>? onPcmChunk = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Text input cannot be empty.", nameof(text));
        }

        return await ExecuteTurnAsync(
            systemInstruction,
            voiceName,
            config,
            async (ws, ct) =>
            {
                var msg = BuildClientContentTextPayload(text);
                await SendJsonAsync(ws, msg, ct).ConfigureAwait(false);
            },
            cancellationToken,
            onPcmChunk).ConfigureAwait(false);
    }

    public static JsonObject BuildClientContentTextPayload(string text)
    {
        return new JsonObject
        {
            ["clientContent"] = new JsonObject
            {
                ["turns"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = text }
                        }
                    }
                },
                ["turnComplete"] = true
            }
        };
    }

    private static async Task<GeminiLiveTurnResult> ExecuteTurnAsync(
        string systemInstruction,
        string voiceName,
        CerebrumConfig config,
        Func<ClientWebSocket, CancellationToken, Task> sendInputAsync,
        CancellationToken cancellationToken,
        Action<byte[]>? onPcmChunk = null)
    {
        string apiKey = config.ResolveGeminiLiveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Gemini Live API key is not configured.");
        }

        string model = string.IsNullOrWhiteSpace(config.GeminiLiveModel)
            ? DefaultModel
            : config.GeminiLiveModel.Trim();
        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            model = "models/" + model;
        }

        string url = $"{DefaultEndpointBase}?key={Uri.EscapeDataString(apiKey)}";
        int timeoutSeconds = Math.Clamp(config.GeminiLiveTimeoutSeconds, 10, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        CancellationToken ct = timeoutCts.Token;

        byte[] receiveBuffer = new byte[16 * 1024];
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        await ws.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);
        try
        {
            var setup = BuildSetupPayload(model, systemInstruction, voiceName);
            await SendJsonAsync(ws, setup, ct).ConfigureAwait(false);

            // Wait for setupComplete before sending input.
            bool setupDone = false;
            while (!setupDone && ws.State == WebSocketState.Open)
            {
                string? raw = await ReceiveTextMessageAsync(ws, receiveBuffer, ct).ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }

                using JsonDocument doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("setupComplete", out _))
                {
                    setupDone = true;
                }
            }

            if (!setupDone)
            {
                throw new InvalidOperationException("Gemini Live closed before setupComplete.");
            }

            await sendInputAsync(ws, ct).ConfigureAwait(false);

            var inputTranscript = new StringBuilder();
            var outputTranscript = new StringBuilder();
            var fallbackText = new StringBuilder();
            using var pcmOut = new MemoryStream();

            while (ws.State == WebSocketState.Open)
            {
                string? raw = await ReceiveTextMessageAsync(ws, receiveBuffer, ct).ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }

                using JsonDocument doc = JsonDocument.Parse(raw);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("goAway", out _))
                {
                    break;
                }

                if (!root.TryGetProperty("serverContent", out JsonElement sc) || sc.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (sc.TryGetProperty("inputTranscription", out JsonElement inTr) &&
                    inTr.TryGetProperty("text", out JsonElement inText) &&
                    inText.ValueKind == JsonValueKind.String)
                {
                    inputTranscript.Append(inText.GetString());
                }

                if (sc.TryGetProperty("outputTranscription", out JsonElement outTr) &&
                    outTr.TryGetProperty("text", out JsonElement outText) &&
                    outText.ValueKind == JsonValueKind.String)
                {
                    outputTranscript.Append(outText.GetString());
                }

                if (sc.TryGetProperty("modelTurn", out JsonElement mt) &&
                    mt.TryGetProperty("parts", out JsonElement parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out JsonElement partTextEl) &&
                            partTextEl.ValueKind == JsonValueKind.String)
                        {
                            bool isThought = part.TryGetProperty("thought", out JsonElement thoughtEl) &&
                                             thoughtEl.ValueKind == JsonValueKind.True;
                            if (!isThought)
                            {
                                fallbackText.Append(partTextEl.GetString());
                            }
                        }

                        if (part.TryGetProperty("inlineData", out JsonElement inlineData) &&
                            inlineData.TryGetProperty("data", out JsonElement dataEl) &&
                            dataEl.ValueKind == JsonValueKind.String)
                        {
                            string? b64 = dataEl.GetString();
                            if (!string.IsNullOrEmpty(b64))
                            {
                                byte[] chunk = Convert.FromBase64String(b64);
                                pcmOut.Write(chunk, 0, chunk.Length);
                                if (onPcmChunk is not null && chunk.Length > 0)
                                {
                                    onPcmChunk(chunk);
                                }
                            }
                        }
                    }
                }

                if (sc.TryGetProperty("turnComplete", out JsonElement tc) && tc.ValueKind == JsonValueKind.True)
                {
                    break;
                }
            }

            string inStr = inputTranscript.ToString().Trim();
            string outStr = outputTranscript.ToString().Trim();
            if (string.IsNullOrEmpty(outStr) && fallbackText.Length > 0)
            {
                outStr = fallbackText.ToString().Trim();
            }
            byte[]? wavBytes = pcmOut.Length > 0
                ? BuildWavFromPcm16Mono(pcmOut.ToArray(), OutputSampleRate)
                : null;

            return new GeminiLiveTurnResult(
                string.IsNullOrEmpty(inStr) ? null : inStr,
                string.IsNullOrEmpty(outStr) ? null : outStr,
                wavBytes);
        }
        finally
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", closeCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort clean close.
                }
            }
        }
    }

    public static JsonObject BuildSetupPayload(string model, string systemInstruction, string voiceName)
    {
        var setup = new JsonObject
        {
            ["model"] = model,
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject
                {
                    ["voiceConfig"] = new JsonObject
                    {
                        ["prebuiltVoiceConfig"] = new JsonObject
                        {
                            ["voiceName"] = string.IsNullOrWhiteSpace(voiceName) ? "Charon" : voiceName.Trim()
                        }
                    }
                }
            },
            ["inputAudioTranscription"] = new JsonObject(),
            ["outputAudioTranscription"] = new JsonObject()
        };

        if (!string.IsNullOrWhiteSpace(systemInstruction))
        {
            setup["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = systemInstruction }
                }
            };
        }

        return new JsonObject { ["setup"] = setup };
    }

    public static byte[] ExtractPcm16FromWav(byte[] wavBytes)
    {
        if (wavBytes == null || wavBytes.Length < 44)
        {
            return Array.Empty<byte>();
        }

        // Fast check for RIFF/WAVE header; scan for 'data' subchunk.
        if (wavBytes[0] == 'R' && wavBytes[1] == 'I' && wavBytes[2] == 'F' && wavBytes[3] == 'F')
        {
            int pos = 12;
            while (pos + 8 <= wavBytes.Length)
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
                if (wavBytes[pos] == 'd' && wavBytes[pos + 1] == 'a' && wavBytes[pos + 2] == 't' && wavBytes[pos + 3] == 'a')
                {
                    int dataStart = pos + 8;
                    int avail = wavBytes.Length - dataStart;
                    int len = (int)Math.Min(chunkSize, (uint)Math.Max(0, avail));
                    var pcm = new byte[len];
                    Buffer.BlockCopy(wavBytes, dataStart, pcm, 0, len);
                    return pcm;
                }

                if (chunkSize == 0)
                {
                    break;
                }

                long nextPos = pos + 8L + chunkSize;
                if ((chunkSize & 1) == 1)
                {
                    nextPos++;
                }

                if (nextPos <= pos || nextPos > wavBytes.Length)
                {
                    break;
                }

                pos = (int)nextPos;
            }
        }

        // Fallback: assume headerless 16-bit PCM.
        return wavBytes;
    }

    public static byte[] BuildWavFromPcm16Mono(byte[] pcmBytes, int sampleRate)
    {
        const short channels = 1;
        const short bitsPerSample = 16;
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = channels * (bitsPerSample / 8);

        byte[] wav = new byte[44 + pcmBytes.Length];
        Span<byte> header = wav.AsSpan(0, 44);
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], 36 + pcmBytes.Length);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header[8..12]);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..36], bitsPerSample);
        Encoding.ASCII.GetBytes("data").CopyTo(header[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..44], pcmBytes.Length);
        Buffer.BlockCopy(pcmBytes, 0, wav, 44, pcmBytes.Length);
        return wav;
    }

    private static async Task SendJsonAsync(ClientWebSocket ws, JsonObject payload, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
