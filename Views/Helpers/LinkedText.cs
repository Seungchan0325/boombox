using Boombox.Core.Models;
using Boombox.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Boombox.Views.Helpers;

/// <summary>
/// Attached property that fills a TextBlock with <see cref="TextLink"/> runs: plain runs as text,
/// artist / album / playlist runs as Hyperlinks that navigate to that page.
/// Usage: <c>helpers:LinkedText.Runs="{x:Bind SubtitleRuns, Mode=OneTime}"</c>.
/// Link colors come from the app-wide Hyperlink* theme resources (metadata-style links).
/// </summary>
public static class LinkedText
{
    public static readonly DependencyProperty RunsProperty = DependencyProperty.RegisterAttached(
        "Runs",
        typeof(object),
        typeof(LinkedText),
        new PropertyMetadata(null, OnRunsChanged));

    public static object? GetRuns(TextBlock textBlock) => textBlock.GetValue(RunsProperty);

    public static void SetRuns(TextBlock textBlock, object? value) => textBlock.SetValue(RunsProperty, value);

    private static void OnRunsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock)
        {
            return;
        }

        textBlock.Inlines.Clear();
        if (e.NewValue is not IEnumerable<TextLink> runs)
        {
            return;
        }

        foreach (var run in runs)
        {
            if (!run.IsLink)
            {
                textBlock.Inlines.Add(new Run { Text = run.Text });
                continue;
            }

            var hyperlink = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
            hyperlink.Inlines.Add(new Run { Text = run.Text });
            var target = run;
            hyperlink.Click += (_, _) => Navigate(target);
            textBlock.Inlines.Add(hyperlink);
        }
    }

    private static void Navigate(TextLink link)
    {
        if (link.TargetKind is not { } kind || string.IsNullOrWhiteSpace(link.TargetBrowseId))
        {
            return;
        }

        var shell = App.CurrentApp.Services.GetRequiredService<ShellViewModel>();
        shell.OpenBrowseItem(new BrowseItem(kind, link.Text, BrowseId: link.TargetBrowseId));
    }
}
