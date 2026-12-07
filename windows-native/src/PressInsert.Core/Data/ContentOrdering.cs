using System.Globalization;
using PressInsert.Core.Contracts;
using PressInsert.Core.Media;
using PressInsert.Core.Search;

namespace PressInsert.Core.Data;

/// <summary>
/// Upstream-compatible star-partitioned sorting, search filtering, and intra-library swap computation.
/// Matches <c>src/utils/contentReorder.ts</c> and <c>src/utils/contentSearch.ts</c>.
/// </summary>
public static class ContentOrdering
{
    public static int CompareStarGroup(ContentRecord a, ContentRecord b)
    {
        if (a.IsStarred && !b.IsStarred) return -1;
        if (!a.IsStarred && b.IsStarred) return 1;
        return 0;
    }

    public static int ComparePosition(ContentRecord a, ContentRecord b)
    {
        var pos = a.Position.CompareTo(b.Position);
        return pos != 0 ? pos : a.Id.CompareTo(b.Id);
    }

    public static int ContentSortPriority(ContentRecord content) =>
        content.ContentType switch
        {
            ContentType.Text => 0,
            ContentType.Url => 1,
            ContentType.File => 2 + FileClassification.Classify(content.FilePath) switch
            {
                FileSubtype.Image => 0,
                FileSubtype.Video => 1,
                FileSubtype.Audio => 2,
                _ => 3,
            },
            _ => 99,
        };

    public static IReadOnlyList<ContentRecord> SortForDisplay(
        IEnumerable<ContentRecord> contents,
        SortMode sortMode = SortMode.Manual,
        SortDirection direction = SortDirection.Asc)
    {
        var list = contents.ToList();
        if (sortMode == SortMode.Manual)
        {
            list.Sort((a, b) =>
            {
                var star = CompareStarGroup(a, b);
                return star != 0 ? star : ComparePosition(a, b);
            });
            return list;
        }

        var dir = direction == SortDirection.Desc ? -1 : 1;
        list.Sort((a, b) =>
        {
            var star = CompareStarGroup(a, b);
            if (star != 0) return star;

            var cmp = sortMode switch
            {
                SortMode.ContentType => CompareByContentType(a, b),
                SortMode.RapidId => a.RapidId.CompareTo(b.RapidId),
                SortMode.Note => CompareByOptionalText(a.NoteText, b.NoteText, a.RapidId, b.RapidId),
                SortMode.RapidAlias => CompareByOptionalText(a.RapidAlias, b.RapidAlias, a.RapidId, b.RapidId),
                _ => ComparePosition(a, b),
            };

            return cmp * dir;
        });

        return list;
    }

    public static IReadOnlyList<ContentRecord> FilterAndSort(
        IEnumerable<ContentRecord> contents,
        IReadOnlyDictionary<long, LibraryRecord> librariesById,
        SearchFilterOptions options,
        SortMode sortMode = SortMode.Manual,
        SortDirection sortDirection = SortDirection.Asc) =>
        FilterAndSort(contents, librariesById, options, sortMode, sortDirection, ocrTextLookup: null, enablePinyinMatch: false);

    public static IReadOnlyList<ContentRecord> FilterAndSort(
        IEnumerable<ContentRecord> contents,
        IReadOnlyDictionary<long, LibraryRecord> librariesById,
        SearchFilterOptions options,
        SortMode sortMode,
        SortDirection sortDirection,
        Func<ContentRecord, string?>? ocrTextLookup,
        bool enablePinyinMatch = true)
    {
        var query = (options.Query ?? string.Empty).Trim();
        var allowedTypes = options.ContentTypes is { Count: > 0 }
            ? new HashSet<ContentType>(options.ContentTypes)
            : null;
        var selectedTags = options.SelectedTags is { Count: > 0 }
            ? options.SelectedTags
                .Select(NormalizeTag)
                .Where(t => t.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var filtered = new List<ContentRecord>();
        foreach (var content in contents)
        {
            if (options.Scope == SearchScope.Current &&
                options.SelectedLibraryId.HasValue &&
                content.LibraryId != options.SelectedLibraryId.Value)
            {
                continue;
            }

            if (allowedTypes is not null && !allowedTypes.Contains(content.ContentType))
            {
                continue;
            }

            if (selectedTags is not null && selectedTags.Count > 0)
            {
                var hasAnyTag = content.Tags.Any(t => selectedTags.Contains(NormalizeTag(t)));
                if (!hasAnyTag)
                {
                    continue;
                }
            }

            if (query.Length > 0 && !MatchesQuery(content, librariesById, options, query, ocrTextLookup, enablePinyinMatch))
            {
                continue;
            }

            filtered.Add(content);
        }

        var hasActiveSearch = query.Length > 0 ||
                              (allowedTypes is { Count: > 0 }) ||
                              (selectedTags is { Count: > 0 });

        if (hasActiveSearch && options.Scope == SearchScope.Global && sortMode == SortMode.Manual)
        {
            var libraryOrder = librariesById.Values
                .OrderBy(l => l.Position)
                .ThenBy(l => l.Id)
                .Select((l, idx) => (l.Id, idx))
                .ToDictionary(x => x.Id, x => x.idx);

            filtered.Sort((a, b) =>
            {
                var star = CompareStarGroup(a, b);
                if (star != 0) return star;

                var updated = NormalizeUpdatedAt(b.UpdatedAt).CompareTo(NormalizeUpdatedAt(a.UpdatedAt));
                if (updated != 0) return updated;

                var libOrderA = libraryOrder.TryGetValue(a.LibraryId, out var oa) ? oa : int.MaxValue;
                var libOrderB = libraryOrder.TryGetValue(b.LibraryId, out var ob) ? ob : int.MaxValue;
                var libOrder = libOrderA.CompareTo(libOrderB);
                if (libOrder != 0) return libOrder;

                var libId = a.LibraryId.CompareTo(b.LibraryId);
                return libId != 0 ? libId : ComparePosition(a, b);
            });
            return filtered;
        }

        return SortForDisplay(filtered, sortMode, sortDirection);
    }

    /// <summary>
    /// Computes dense position updates for moving <paramref name="selectedContentIds"/> below
    /// <paramref name="targetContentId"/> within the same star group in Manual sort mode.
    /// Returns <see langword="null"/> if the operation is disallowed (non-manual sort, mixed or cross-star groups).
    /// </summary>
    public static IReadOnlyList<ContentPositionUpdate>? ComputeSwapBelowTarget(
        IReadOnlyList<ContentRecord> libraryContents,
        IReadOnlyList<long> selectedContentIds,
        long targetContentId,
        SortMode sortMode = SortMode.Manual)
    {
        if (sortMode != SortMode.Manual || selectedContentIds.Count == 0)
        {
            return null;
        }

        var ordered = SortForDisplay(libraryContents, SortMode.Manual, SortDirection.Asc).ToList();
        var byId = ordered.ToDictionary(c => c.Id);

        if (!byId.TryGetValue(targetContentId, out var target))
        {
            return null;
        }

        var selectedSet = new HashSet<long>();
        var selectedItems = new List<ContentRecord>();
        foreach (var id in selectedContentIds)
        {
            if (byId.TryGetValue(id, out var item) && selectedSet.Add(id))
            {
                selectedItems.Add(item);
            }
        }

        if (selectedItems.Count == 0)
        {
            return null;
        }

        // Reject cross-star-group swaps and mixed-star selections.
        if (selectedItems.Any(item => item.IsStarred != target.IsStarred))
        {
            return null;
        }

        // No-op if target itself is the only selected item.
        if (selectedSet.Count == 1 && selectedSet.Contains(targetContentId))
        {
            return null;
        }

        // Single-item swap (when target is not in selectedSet): move selection directly below target.
        var remaining = ordered.Where(c => !selectedSet.Contains(c.Id)).ToList();
        var targetIndex = remaining.FindIndex(c => c.Id == targetContentId);
        if (targetIndex < 0)
        {
            return null;
        }

        remaining.InsertRange(targetIndex + 1, selectedItems);

        var updates = new List<ContentPositionUpdate>(remaining.Count);
        for (var i = 0; i < remaining.Count; i++)
        {
            updates.Add(new ContentPositionUpdate(remaining[i].Id, i));
        }

        return updates;
    }

    public static string NormalizeTag(string? tag) =>
        string.IsNullOrWhiteSpace(tag) ? string.Empty : tag.Trim();

    private static bool MatchesQuery(
        ContentRecord content,
        IReadOnlyDictionary<long, LibraryRecord> librariesById,
        SearchFilterOptions options,
        string query,
        Func<ContentRecord, string?>? ocrTextLookup,
        bool enablePinyinMatch)
    {
        bool MatchField(string? value) =>
            !string.IsNullOrEmpty(value) &&
            (enablePinyinMatch
                ? PinyinMatcher.Matches(value, query)
                : value.Contains(query, StringComparison.OrdinalIgnoreCase));

        if (MatchField(content.TextValue))
        {
            return true;
        }

        if (MatchField(content.UrlValue))
        {
            return true;
        }

        if (MatchField(content.FilePath))
        {
            return true;
        }

        if (options.MatchNote && MatchField(content.NoteText))
        {
            return true;
        }

        if (content.Tags.Any(MatchField))
        {
            return true;
        }

        if (ocrTextLookup is not null && MatchField(ocrTextLookup(content)))
        {
            return true;
        }

        if (options.Scope == SearchScope.Global &&
            librariesById.TryGetValue(content.LibraryId, out var lib) &&
            MatchField(lib.Name))
        {
            return true;
        }

        if (options.MatchRapidId &&
            content.RapidId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (options.MatchRapidAlias &&
            !string.IsNullOrEmpty(content.RapidAlias) &&
            content.RapidAlias.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static int CompareByContentType(ContentRecord a, ContentRecord b)
    {
        var prio = ContentSortPriority(a).CompareTo(ContentSortPriority(b));
        if (prio != 0) return prio;

        var extA = FileClassification.GetFileExtension(a.FilePath);
        var extB = FileClassification.GetFileExtension(b.FilePath);
        var ext = string.CompareOrdinal(extA, extB);
        return ext != 0 ? ext : a.RapidId.CompareTo(b.RapidId);
    }

    private static int CompareByOptionalText(string? aText, string? bText, long aRapidId, long bRapidId)
    {
        var hasA = !string.IsNullOrEmpty(aText);
        var hasB = !string.IsNullOrEmpty(bText);

        if (hasA && hasB)
        {
            var cmp = CompareNaturalIgnorePunctuation(aText!, bText!);
            return cmp != 0 ? cmp : aRapidId.CompareTo(bRapidId);
        }

        if (hasA) return -1;
        if (hasB) return 1;
        return aRapidId.CompareTo(bRapidId);
    }

    private static long NormalizeUpdatedAt(long updatedAt) =>
        updatedAt > 9_999_999_999L ? updatedAt / 1000L : updatedAt;

    /// <summary>
    /// Natural case-insensitive comparison ignoring punctuation (mirrors
    /// <c>Intl.Collator("en", { numeric: true, sensitivity: "base", ignorePunctuation: true })</c>).
    /// </summary>
    private static int CompareNaturalIgnorePunctuation(string left, string right)
    {
        var a = StripPunctuation(left);
        var b = StripPunctuation(right);

        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            if (char.IsAsciiDigit(a[ia]) && char.IsAsciiDigit(b[ib]))
            {
                var startA = ia;
                while (ia < a.Length && char.IsAsciiDigit(a[ia])) ia++;
                var startB = ib;
                while (ib < b.Length && char.IsAsciiDigit(b[ib])) ib++;

                var numA = a.AsSpan(startA, ia - startA).TrimStart('0');
                var numB = b.AsSpan(startB, ib - startB).TrimStart('0');

                var lenCmp = numA.Length.CompareTo(numB.Length);
                if (lenCmp != 0) return lenCmp;

                var digCmp = numA.CompareTo(numB, StringComparison.Ordinal);
                if (digCmp != 0) return digCmp;
                continue;
            }

            var ca = char.ToUpperInvariant(a[ia]);
            var cb = char.ToUpperInvariant(b[ib]);
            if (ca != cb)
            {
                return ca.CompareTo(cb);
            }

            ia++;
            ib++;
        }

        return a.Length.CompareTo(b.Length);
    }

    private static string StripPunctuation(string value)
    {
        var chars = new char[value.Length];
        var len = 0;
        foreach (var ch in value)
        {
            if (!char.IsPunctuation(ch))
            {
                chars[len++] = ch;
            }
        }

        return new string(chars, 0, len);
    }
}
