using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Commands;
using NexDesk.WinBridge.Interop;
using Xunit;

public class GameInputTests
{
    [Fact]
    public void RelativeMoveHasNoAbsoluteFlagsAndRejectsOutOfRange()
    {
        var move = InputInjector.CreateRelative(-21, 11).u.mi;
        Assert.Equal((-21, 11, 1u), (move.dx, move.dy, move.dwFlags));
        Assert.Throws<UsageException>(() => StatefulInput.Apply("test",
            @"[{""kind"":""move_rel"",""dx"":4097,""dy"":0}]"));
    }

    [Fact]
    public void SideButtonsHaveDistinctDataAndSharedFlags()
    {
        foreach (var (button, data) in new[] { (MouseButtonKind.X1, 1u), (MouseButtonKind.X2, 2u) })
        {
            var down = InputInjector.CreateButton(button, true).u.mi;
            var up = InputInjector.CreateButton(button, false).u.mi;
            Assert.Equal((0x80u, data), (down.dwFlags, down.mouseData));
            Assert.Equal((0x100u, data), (up.dwFlags, up.mouseData));
        }
    }

    [Theory]
    [InlineData(24000)]
    [InlineData(48000)]
    public void MonoPcmChunksAreTwentyMilliseconds(int rate)
    {
        var output = new List<byte[]>();
        var mixer = new LoopbackPcm(new LoopbackPcm.MixFormat(48000, 2, 2, 4, false), output.Add, rate);
        mixer.Append(Array.Empty<byte>(), 1920, true);
        Assert.Equal(2, output.Count);
        Assert.All(output, bytes => Assert.Equal(rate * 2 / 50, bytes.Length));
    }
}
