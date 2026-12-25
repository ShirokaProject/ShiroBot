using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Models;

namespace ShiroBot.Verification;

internal static class MessageActivityVerification
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"shirobot-activity-{Guid.NewGuid():N}");
        try
        {
            await VerifySseInterleavedUpdatesAndPingsAsync(root);
            Console.WriteLine("PASS MessageActivityStore SSE handles interleaved updates, keepalive pings and clean disconnect.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task VerifySseInterleavedUpdatesAndPingsAsync(string root)
    {
        using var store = new MessageActivityStore(root);
        var pipe = new Pipe();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

        var streamTask = store.StreamAsync(pipe.Writer.AsStream(), streamCts.Token, TimeSpan.FromMilliseconds(40));
        using var reader = new StreamReader(pipe.Reader.AsStream(), Encoding.UTF8);

        // 1. Initial connected event.
        using (var connected = await ReadDataEventAsync(reader, cts.Token))
        {
            if (connected.RootElement.GetProperty("type").GetString() != "connected")
                throw new Exception("Activity SSE did not send connected event.");
        }

        // 2. First message arrives before keepalive ticks (regression: must not double-await PeriodicTimer).
        store.RecordIncoming(CreateMessage("adapter-a", "10001", "m1", "first"));
        using (var first = await ReadDataEventAsync(reader, cts.Token))
        {
            if (first.RootElement.GetProperty("type").GetString() != "update" ||
                first.RootElement.GetProperty("channel_id").GetString() != "10001")
                throw new Exception("Activity SSE did not emit first update.");
        }

        // 3. Second message right away (regression: consecutive updates must keep the single PeriodicTimer wait intact).
        store.RecordIncoming(CreateMessage("adapter-a", "10001", "m2", "second"));
        using (var second = await ReadDataEventAsync(reader, cts.Token))
        {
            if (second.RootElement.GetProperty("type").GetString() != "update")
                throw new Exception("Activity SSE did not emit second update.");
        }

        // 4. Wait for a keepalive ping (regression: must not double-await SingleReader channel).
        await ReadPingAsync(reader, cts.Token);

        // 5. Third message after keepalive ping must still stream cleanly.
        store.RecordIncoming(CreateMessage("adapter-b", "20002", "m3", "third"));
        using (var third = await ReadDataEventAsync(reader, cts.Token))
        {
            if (third.RootElement.GetProperty("adapter_id").GetString() != "adapter-b" ||
                third.RootElement.GetProperty("channel_id").GetString() != "20002")
                throw new Exception("Activity SSE failed after keepalive ping.");
        }

        // 6. Clean cancellation ends StreamAsync without leaking or throwing non-cancellation errors.
        await streamCts.CancelAsync();
        try
        {
            await streamTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static MessageEvent CreateMessage(string adapterId, string channelId, string messageId, string text) =>
        new()
        {
            Platform = "qq",
            InstanceId = adapterId,
            MessageId = messageId,
            Channel = new Channel(channelId, ChannelType.Group) { Name = $"Group {channelId}" },
            Sender = new User("42") { Name = "Tester" },
            Segments = [new TextSegment(text)],
            Timestamp = DateTimeOffset.Now
        };

    private static async Task<JsonDocument> ReadDataEventAsync(StreamReader reader, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                return JsonDocument.Parse(line[6..]);
        throw new EndOfStreamException("Activity SSE closed before data event.");
    }

    private static async Task ReadPingAsync(StreamReader reader, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
            if (line == ": ping") return;
        throw new EndOfStreamException("Activity SSE closed before keepalive ping.");
    }
}
