using Boombox.Core.Models;

namespace Boombox.ViewModels;

/// <summary>One row in the title-bar search box's suggestion list.</summary>
public sealed class SearchSuggestionItem
{
    public SearchSuggestionItem(SearchSuggestion source)
    {
        Source = source;
    }

    public SearchSuggestion Source { get; }

    public string Text => Source.Text;

    public string Subtitle => Source.Item?.Subtitle ?? string.Empty;

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public string? ThumbnailUrl => Source.Item?.ThumbnailUrl;

    public bool IsEntity => Source.Kind == SearchSuggestionKind.Entity;

    public bool IsHistory => Source.Kind == SearchSuggestionKind.History;

    public bool IsArtist => Source.Item?.Kind == BrowseItemKind.Artist;

    /// <summary>Clock for history, magnifier for completions (entities show artwork instead).</summary>
    public string Glyph => IsHistory ? "" : "";

    public bool CanRemove => IsHistory && !string.IsNullOrWhiteSpace(Source.FeedbackToken);

    /// <summary>What a text/history suggestion searches for.</summary>
    public string Query => Source.Query ?? Source.Text;

    // AutoSuggestBox shows ToString() in the box when the item is highlighted with the keyboard.
    public override string ToString() => Text;
}
