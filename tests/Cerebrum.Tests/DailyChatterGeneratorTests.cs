using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Prompts;
using Xunit;

namespace Cerebrum.Tests;

public sealed class DailyChatterGeneratorTests
{
    [Fact]
    public async Task EnsureDailyPoolAsync_CachesTenLinesPerInGameDayAndRefreshesNextDay()
    {
        var llmCalls = 0;
        var generatedLines = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"{i}. Atmospheric village remark number {i}."));

        using var fakeLlm = new DelegateLlmClient(async (_, _) =>
        {
            Interlocked.Increment(ref llmCalls);
            await Task.Delay(15);
            return new LlmCompletionResult(generatedLines);
        });

        using var generator = new DailyChatterGenerator(fakeLlm, new CerebrumConfig { Language = "en" });
        var day1 = new WorldContext("slot_1", "Spring", Year: 1, Day: 1, TimeOfDay: "Morning", Weather: "Clear");
        var day2 = day1 with { Day = 2 };

        // Concurrent calls for the same day must hit LLM only once.
        var results = await Task.WhenAll(
            generator.EnsureDailyPoolAsync(day1),
            generator.EnsureDailyPoolAsync(day1),
            generator.EnsureDailyPoolAsync(day1));

        Assert.Equal(1, llmCalls);
        Assert.All(results, count => Assert.Equal(DailyChatterGenerator.LinesPerDay, count));
        Assert.True(generator.HasLinesForDay(day1));
        Assert.False(generator.HasLinesForDay(day2));

        Assert.True(generator.TryDequeueLine(day1, out var firstLine));
        Assert.Equal("Atmospheric village remark number 1.", firstLine);

        // Subsequent EnsureDailyPoolAsync on the same day uses cache (no extra LLM call).
        await generator.EnsureDailyPoolAsync(day1);
        Assert.Equal(1, llmCalls);

        // Next in-game day triggers fresh generation.
        var day2Count = await generator.EnsureDailyPoolAsync(day2);
        Assert.Equal(DailyChatterGenerator.LinesPerDay, day2Count);
        Assert.Equal(2, llmCalls);

        // Different SaveSlotId on the same day triggers fresh generation.
        var otherSlot = day2 with { SaveSlotId = "slot_2" };
        Assert.False(generator.HasLinesForDay(otherSlot));
        Assert.False(generator.HasAttemptedDay(otherSlot));
        await generator.EnsureDailyPoolAsync(otherSlot);
        Assert.Equal(3, llmCalls);
        Assert.True(generator.HasAttemptedDay(otherSlot));

        // Exhausting all 10 lines keeps HasAttemptedDay == true so no redundant LLM calls occur.
        for (var i = 0; i < DailyChatterGenerator.LinesPerDay; i++)
        {
            Assert.True(generator.TryDequeueLine(otherSlot, out _));
        }

        Assert.False(generator.HasLinesForDay(otherSlot));
        Assert.True(generator.HasAttemptedDay(otherSlot));
        await generator.EnsureDailyPoolAsync(otherSlot);
        Assert.Equal(3, llmCalls);

        // Reset() clears cache and attempted flag so the same day+slot regenerates.
        generator.Reset();
        Assert.False(generator.HasLinesForDay(otherSlot));
        Assert.False(generator.HasAttemptedDay(otherSlot));
        await generator.EnsureDailyPoolAsync(otherSlot);
        Assert.Equal(4, llmCalls);
    }

    private sealed class DelegateLlmClient : ILlmClient
    {
        private readonly Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<LlmCompletionResult>> _complete;

        public DelegateLlmClient(Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<LlmCompletionResult>> complete)
        {
            _complete = complete;
        }

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken = default) => _complete(messages, cancellationToken);

        public Task<LlmCompletionResult> StreamChatAsync(
            IReadOnlyList<ChatMessage> messages,
            Action<string> onDelta,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Dispose() { }
    }
}
