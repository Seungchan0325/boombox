using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;

namespace Boombox.Integration;

/// <summary>
/// Reads <c>AppActivationArguments.Data</c>, which is typed <c>object</c>. Under NativeAOT CsWinRT
/// can't always find the runtime class behind it and hands over a plain <see cref="WinRT.IInspectable"/>,
/// so an <c>is</c>/<c>as</c> test against a sealed runtime class is false and the activation is lost.
/// These project the pointer to the expected type explicitly instead.
/// </summary>
internal static class ActivationData
{
    public static AppNotificationActivatedEventArgs? AsNotificationArgs(object? data) => data switch
    {
        AppNotificationActivatedEventArgs args => args,
        WinRT.IInspectable inspectable => AppNotificationActivatedEventArgs.FromAbi(inspectable.ThisPtr),
        _ => null
    };

    public static ILaunchActivatedEventArgs? AsLaunchArgs(object? data) => data switch
    {
        ILaunchActivatedEventArgs args => args,
        // The Launch kind's Data is this Windows.ApplicationModel class, not the WinUI one the
        // analyzer suggests (Microsoft.UI.Xaml.LaunchActivatedEventArgs is OnLaunched's argument).
#pragma warning disable WUI1001
        WinRT.IInspectable inspectable => LaunchActivatedEventArgs.FromAbi(inspectable.ThisPtr),
#pragma warning restore WUI1001
        _ => null
    };
}
