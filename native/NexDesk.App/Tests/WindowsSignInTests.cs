using NexDesk.App.Services;
using Xunit;

namespace NexDesk.Windows.Tests;

public sealed class WindowsSignInTests
{
    private const string Local = "http://127.0.0.1:18792/?desktopApp=1";
    [Fact]
    public void NativePromptIsSeparateAndBoundToTheGateway()
    {
        var gateway = new Uri(Local);
        var request = WindowsSignIn.Build(gateway, Local, "studio.example");
        Assert.NotNull(request);
        Assert.False(request!.UseShellExecute);
        Assert.Equal(new[] { "/public", "/prompt", "/v:studio.example" }, request.ArgumentList);
        Assert.Null(WindowsSignIn.Build(gateway, "http://127.0.0.1:3333/", "studio.example"));
        Assert.Null(WindowsSignIn.Build(gateway, Local, "studio.example /other"));
        Assert.Null(WindowsSignIn.Build(gateway, Local, "127.0.0.1"));
        Assert.Null(WindowsSignIn.Build(gateway, Local, "file:///C:/host.rdp"));
    }
}
