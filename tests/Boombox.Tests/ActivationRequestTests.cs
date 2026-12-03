using System.Runtime.InteropServices;
using Boombox.Integration;
using Xunit;

namespace Boombox.Tests;

public sealed class ActivationRequestTests
{
    private const int RpcCallFailed = unchecked((int)0x800706BE);

    [Fact]
    public void Capture_ReturnsWhatWasRead()
    {
        var request = ActivationRequest.Capture(() => new ActivationRequest(ActivationRequestKind.Launch, "--jump playlist:VLLM"));

        Assert.Equal(ActivationRequestKind.Launch, request.Kind);
        Assert.Equal("--jump playlist:VLLM", request.LaunchArguments);
    }

    [Fact]
    public void Capture_LaunchingInstanceGone_TreatsItAsAPlainLaunch()
    {
        // A redirected activation's arguments read after the launching instance exited.
        Exception? reported = null;
        var request = ActivationRequest.Capture(
            () => throw new COMException("The remote procedure call failed.", RpcCallFailed),
            ex => reported = ex);

        Assert.Same(ActivationRequest.PlainLaunch, request);
        Assert.Equal(ActivationRequestKind.Launch, request.Kind);
        Assert.Null(request.LaunchArguments);
        Assert.Null(request.NotificationArguments);
        Assert.Equal(RpcCallFailed, Assert.IsType<COMException>(reported).HResult);
    }

    [Fact]
    public void Capture_KeepsNotificationArguments()
    {
        var arguments = new Dictionary<string, string> { ["action"] = "next" };
        var request = ActivationRequest.Capture(() => new ActivationRequest(ActivationRequestKind.AppNotification, NotificationArguments: arguments));

        Assert.Equal(ActivationRequestKind.AppNotification, request.Kind);
        Assert.Equal("next", request.NotificationArguments!["action"]);
    }
}
