using System.IO;
using System.Windows.Threading;
using Vision.App.Model.Code;

namespace Vision.App.Tests;

/// <summary>A terminal tab whose shell exits by itself (`exit`) gives its pseudo console back at once, and the tab still
/// takes typing, resizing, Terminate and closing without trouble.</summary>
public sealed class TerminalSessionTests
{
    [Fact]
    public void AShellThatExitsByItselfLetsGoOfItsConsole() => UiThread.Run(async () =>
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var session = new TerminalSession(Path.GetTempPath(), Dispatcher.CurrentDispatcher);
        session.Start(80, 24, $"\"{cmd}\" /d /c exit /b 4");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (session.ExitCode is null && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(4, session.ExitCode);
        Assert.False(session.IsRunning);
        Assert.Contains("[process exited with code 4]", session.Transcript);

        // Released already: none of these may throw, here or on a pool thread.
        session.Send("echo hi\r");
        session.Resize(100, 30);
        session.Clear();
        session.Terminate();
        session.Dispose();
        await Task.Delay(1_500);
    });
}
