using System.Text.Json.Nodes;
using Cerebrum.Core.Audio;
using Cerebrum.Core.Config;
using Xunit;

namespace Cerebrum.Tests;

public sealed class GeminiLiveTests
{
    [Fact]
    public void BuildWavAndExtractPcm_RoundTripsExactBytes()
    {
        byte[] pcm = new byte[640];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (byte)(i % 251);
        }

        byte[] wav = GeminiLiveClient.BuildWavFromPcm16Mono(pcm, 24000);
        Assert.Equal(44 + pcm.Length, wav.Length);
        Assert.Equal((byte)'R', wav[0]);
        Assert.Equal((byte)'I', wav[1]);
        Assert.Equal((byte)'F', wav[2]);
        Assert.Equal((byte)'F', wav[3]);

        byte[] extracted = GeminiLiveClient.ExtractPcm16FromWav(wav);
        Assert.Equal(pcm, extracted);
    }

    [Fact]
    public void BuildSetupPayload_FollowsBidiGenerateContentSchema()
    {
        JsonObject payload = GeminiLiveClient.BuildSetupPayload("models/gemini-live-1", "You are Niesul.", "Charon");
        JsonObject setup = payload["setup"]!.AsObject();

        Assert.Equal("models/gemini-live-1", setup["model"]!.GetValue<string>());
        Assert.Equal("AUDIO", setup["generationConfig"]!["responseModalities"]![0]!.GetValue<string>());
        Assert.Equal(
            "Charon",
            setup["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]!.GetValue<string>());
        Assert.NotNull(setup["inputAudioTranscription"]);
        Assert.NotNull(setup["outputAudioTranscription"]);
        Assert.Equal("You are Niesul.", setup["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void MapVoiceForNpc_SelectsExpectedVoice()
    {
        Assert.Equal("Kore", GeminiLiveClient.MapVoiceForNpc("Female", 25, "Charon", "Kore"));
        Assert.Equal("Orus", GeminiLiveClient.MapVoiceForNpc("Male", 62, "Charon", "Kore"));
        Assert.Equal("Charon", GeminiLiveClient.MapVoiceForNpc("Male", 24, "Charon", "Kore"));

        string v1 = GeminiLiveClient.MapVoiceForNpc("Derwan_71a5cb94", "Derwan", null, 39, "Charon", "Kore");
        string v2 = GeminiLiveClient.MapVoiceForNpc("Markuslaw_e0be8b06", "Markuslaw", null, 46, "Charon", "Kore");
        string v3 = GeminiLiveClient.MapVoiceForNpc("Poznomir_ffac1253", "Poznomir", null, 34, "Charon", "Kore");

        Assert.Equal(v1, GeminiLiveClient.MapVoiceForNpc("Derwan_71a5cb94", "Derwan", null, 39, "Charon", "Kore"));
        Assert.True(new HashSet<string> { v1, v2, v3 }.Count >= 2);
        Assert.Equal("gemini-4-live", GeminiLiveClient.DefaultModel);
    }

    [Fact]
    public void ResolveGeminiLiveApiKey_FallsBackToGeminiProviderKey()
    {
        var cfg = new CerebrumConfig
        {
            Provider = LlmProviderPreset.OpenRouter,
            ApiKey = "openrouter-key",
            GeminiLiveApiKey = string.Empty
        };
        cfg.ProviderApiKeys["Gemini"] = "gemini-saved-key";
        Assert.Equal("gemini-saved-key", cfg.ResolveGeminiLiveApiKey());

        cfg.GeminiLiveApiKey = "explicit-live-key";
        Assert.Equal("explicit-live-key", cfg.ResolveGeminiLiveApiKey());
    }

    [Fact]
    public void ExtractPcm16FromWav_CorruptChunkSizeUintMaxValue_DoesNotHangOrThrow()
    {
        byte[] badWav = new byte[44];
        badWav[0] = (byte)'R'; badWav[1] = (byte)'I'; badWav[2] = (byte)'F'; badWav[3] = (byte)'F';
        BitConverter.GetBytes(36u).CopyTo(badWav, 4);
        badWav[8] = (byte)'W'; badWav[9] = (byte)'A'; badWav[10] = (byte)'V'; badWav[11] = (byte)'E';
        badWav[12] = (byte)'J'; badWav[13] = (byte)'U'; badWav[14] = (byte)'N'; badWav[15] = (byte)'K';
        BitConverter.GetBytes(uint.MaxValue).CopyTo(badWav, 16);

        byte[] extracted = GeminiLiveClient.ExtractPcm16FromWav(badWav);
        Assert.NotNull(extracted);
    }

    [Fact]
    public void ExtractPcm16FromWav_ZeroChunkSize_DoesNotInfiniteLoop()
    {
        byte[] zeroChunkWav = new byte[44];
        zeroChunkWav[0] = (byte)'R'; zeroChunkWav[1] = (byte)'I'; zeroChunkWav[2] = (byte)'F'; zeroChunkWav[3] = (byte)'F';
        BitConverter.GetBytes(36u).CopyTo(zeroChunkWav, 4);
        zeroChunkWav[8] = (byte)'W'; zeroChunkWav[9] = (byte)'A'; zeroChunkWav[10] = (byte)'V'; zeroChunkWav[11] = (byte)'E';
        zeroChunkWav[12] = (byte)'J'; zeroChunkWav[13] = (byte)'U'; zeroChunkWav[14] = (byte)'N'; zeroChunkWav[15] = (byte)'K';
        BitConverter.GetBytes(0u).CopyTo(zeroChunkWav, 16);

        byte[] extracted = GeminiLiveClient.ExtractPcm16FromWav(zeroChunkWav);
        Assert.NotNull(extracted);
    }

    [Fact]
    public void BuildClientContentTextPayload_FollowsOfficialSchema()
    {
        JsonObject payload = GeminiLiveClient.BuildClientContentTextPayload("Привет, староста!");
        JsonObject clientContent = payload["clientContent"]!.AsObject();
        Assert.True(clientContent["turnComplete"]!.GetValue<bool>());

        JsonObject turn = clientContent["turns"]![0]!.AsObject();
        Assert.Equal("user", turn["role"]!.GetValue<string>());
        Assert.Equal("Привет, староста!", turn["parts"]![0]!["text"]!.GetValue<string>());
    }
}
