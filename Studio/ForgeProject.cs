using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenTtsStudio;

internal sealed record SpeechSettings(Guid? Voice, string Language, double Speed, bool Compact, bool RussianStress = false);

internal sealed record VoiceRange(int Start, int Length, Guid? Voice = null, string? Language = null, double? Speed = null, bool? Compact = null, bool RussianStress = false)
{
    [JsonIgnore]
    public int End => Start + Length;
    [JsonIgnore]
    public bool HasSettings => Voice is not null || Language is not null || Speed is not null || Compact is not null || RussianStress;

    public SpeechSettings Resolve(SpeechSettings defaults) =>
        new(Voice ?? defaults.Voice, RussianStress ? "Russian" : Language ?? defaults.Language,
            Speed ?? defaults.Speed, !RussianStress && (Compact ?? defaults.Compact), RussianStress);
}

internal sealed record SpeechPart(int Start, int Length, SpeechSettings Settings, string Text, string Key);
internal sealed record FixedSection(int Start, int End);
internal sealed record ProjectChapter(int Start, string Title);

internal sealed class ForgeProject
{
    internal const int SegmentLengthLimit = 260;
    public int Version { get; set; } = 4;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Compact { get; set; }
    public string Language { get; set; } = "Auto";
    public double Speed { get; set; } = 1;
    public bool IncludeVoices { get; set; }
    public bool ShowLongSectionWarnings { get; set; } = true;
    public List<VoiceRange> Voices { get; set; } = [];
    public List<int> Cuts { get; set; } = [];
    public List<int> ManualCuts { get; set; } = [];
    public List<FixedSection> FixedSections { get; set; } = [];
    public List<ProjectChapter> Chapters { get; set; } = [];

    [JsonIgnore]
    public SpeechSettings Defaults => new(null, Language, Speed, Compact);

    public VoiceRange? RangeAt(int position) =>
        Voices.FirstOrDefault(range => range.Start <= position && position < range.End);

    public void Assign(int start, int length, Func<VoiceRange, VoiceRange> change, bool mergeIdentical = true)
    {
        var end = start + length;
        var cursor = start;
        var ranges = new List<VoiceRange>();
        foreach (var range in Voices)
        {
            if (range.End <= start || range.Start >= end) ranges.Add(range);
            else
            {
                if (range.Start < start) ranges.Add(range with { Length = start - range.Start });
                var first = Math.Max(start, range.Start);
                var last = Math.Min(end, range.End);
                if (cursor < first) ranges.Add(change(new(cursor, first - cursor)));
                ranges.Add(change(range with { Start = first, Length = last - first }));
                cursor = last;
                if (range.End > end) ranges.Add(range with { Start = end, Length = range.End - end });
            }
        }
        if (cursor < end) ranges.Add(change(new(cursor, end - cursor)));
        Voices = mergeIdentical ? Merge(ranges) : ranges.Where(range => range.HasSettings).OrderBy(range => range.Start).ToList();
    }

    public void AssignVoice(int start, int length, SpeechSettings settings)
    {
        var end = start + length;
        Assign(start, length, range => new(range.Start, range.Length, settings.Voice, settings.Language, settings.Speed, settings.Compact, settings.RussianStress),
            mergeIdentical: false);
        Voices = CoalesceVoices((left, right) =>
            (left.Start < end && left.End > start) || (right.Start < end && right.End > start),
            (left, right) => Cuts.RemoveAll(cut => cut >= left.End && cut <= right.Start));
    }

    public bool CanSplit(int start, int end, int position) =>
        position > start && position < end &&
        !(char.IsHighSurrogate(Text[position - 1]) && char.IsLowSurrogate(Text[position])) &&
        !IsCombiningMark(Text, position) &&
        !ManualCuts.Contains(position);

    public bool Split(int start, int end, int position)
    {
        if (!CanSplit(start, end, position)) return false;
        ManualCuts.Add(position);
        AddCut(start);
        AddCut(end);
        return true;
    }

    public bool CanMoveBoundary(SpeechPart left, SpeechPart right, int position)
    {
        var end = right.Start + right.Length;
        if (position <= left.Start || position >= end || (position >= left.Start + left.Length && position <= right.Start))
            return false;
        return Array.BinarySearch(StringInfo.ParseCombiningCharacters(Text[left.Start..end]), position - left.Start) >= 0
            && !Text.AsSpan(left.Start, position - left.Start).IsWhiteSpace()
            && !Text.AsSpan(position, end - position).IsWhiteSpace();
    }

    public bool MoveBoundary(SpeechPart left, SpeechPart right, int position)
    {
        if (!CanMoveBoundary(left, right, position)) return false;
        var end = right.Start + right.Length;
        var leftEnd = left.Start + left.Length;
        var leftVoice = RangeAt(left.Start);
        var rightVoice = RangeAt(right.Start);
        Cuts.RemoveAll(cut => cut >= leftEnd && cut <= right.Start);
        ManualCuts.RemoveAll(cut => cut >= leftEnd && cut <= right.Start);
        Assign(left.Start, position - left.Start, range => KeepSettings(range, leftVoice));
        Assign(position, end - position, range => KeepSettings(range, rightVoice));
        AddCut(left.Start);
        AddCut(end);
        ManualCuts.Add(position);
        RemoveFixedSections(left.Start, end);
        FixedSections.Add(new(left.Start, position));
        FixedSections.Add(new(position, end));
        return true;

        static VoiceRange KeepSettings(VoiceRange range, VoiceRange? source) => source is null
            ? new(range.Start, range.Length)
            : source with { Start = range.Start, Length = range.Length };
    }

    public void MergeSegments(int start, int end, SpeechSettings settings)
    {
        RecalculateSegments((start, end));
        Assign(start, end - start, range => settings == Defaults ? new(range.Start, range.Length)
            : new(range.Start, range.Length, settings.Voice, settings.Language, settings.Speed, settings.Compact, settings.RussianStress));
        AddCut(start);
        AddCut(end);
        FixedSections.Add(new(start, end));
    }

    public void RecalculateLongSegments(IEnumerable<SpeechPart> segments)
    {
        foreach (var part in segments)
        {
            var end = part.Start + part.Length;
            RemoveFixedSections(part.Start, end);
            AddCut(part.Start);
            AddCut(end);
        }
    }

    public const string StressMark = "\u0301";

    public static bool CanAddStressMark(string text, int position) => position > 0 && position <= text.Length &&
        "аеёиоуыэюяАЕЁИОУЫЭЮЯ".Contains(text[position - 1]) &&
        (position == text.Length || !IsCombiningMark(text, position));

    private static bool IsCombiningMark(string text, int position) => CharUnicodeInfo.GetUnicodeCategory(text, position)
        is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public (int Start, int Length) VoiceTargetAt(VoiceRange range, int position)
    {
        if (!ManualCuts.Any(cut => cut > range.Start && cut < range.End))
            return (range.Start, range.Length);
        var start = range.Start;
        var end = range.End;
        foreach (var cut in ManualCuts.Concat(Cuts))
        {
            if (cut <= position) start = Math.Max(start, cut);
            else end = Math.Min(end, cut);
        }
        return (start, end - start);
    }

    private void AddCut(int position)
    {
        if (position > 0 && position < Text.Length && !Cuts.Contains(position)) Cuts.Add(position);
    }

    public void ChangeText(string replacement)
    {
        if (Text == replacement) return;
        var start = 0;
        while (start < Text.Length && start < replacement.Length && Text[start] == replacement[start]) start++;
        var oldEnd = Text.Length;
        var newEnd = replacement.Length;
        while (oldEnd > start && newEnd > start && Text[oldEnd - 1] == replacement[newEnd - 1]) { oldEnd--; newEnd--; }
        ReplaceText(replacement, start, oldEnd, newEnd);
    }

    public void ReplaceTextAt(int position, int length, string value, bool unassigned, bool attachToPrevious = false)
    {
        var end = position + length;
        ReplaceText(string.Concat(Text.AsSpan(0, position), value.AsSpan(), Text.AsSpan(end)), position, end,
            position + value.Length, attachToPrevious);
        if (unassigned && value.Length > 0) Assign(position, value.Length, range => new(range.Start, range.Length));
    }

    public void ReplaceTextKeepingVoice(int position, int length, string value)
    {
        if (Text.AsSpan(position, length).SequenceEqual(value)) return;
        var voice = RangeAt(position);
        ReplaceTextAt(position, length, value, unassigned: false);
        if (voice is not null && value.Length > 0)
            Assign(position, value.Length, range => voice with { Start = range.Start, Length = range.Length });
    }

    public void ReplaceTextMatches(List<int> starts, int length, string value)
    {
        if (starts.Count == 0) return;
        var source = Text;
        var result = new StringBuilder(source.Length);
        var ranges = new List<VoiceRange>();
        var delta = value.Length - length;
        var voiceIndex = 0;
        var cursor = 0;
        foreach (var start in starts)
        {
            AppendOriginal(cursor, start);
            while (voiceIndex < Voices.Count && Voices[voiceIndex].End <= start) voiceIndex++;
            if (value.Length > 0 && voiceIndex < Voices.Count && Voices[voiceIndex].Start <= start)
                ranges.Add(Voices[voiceIndex] with { Start = result.Length, Length = value.Length });
            result.Append(value);
            cursor = start + length;
        }
        AppendOriginal(cursor, source.Length);
        Text = result.ToString();
        Voices = Merge(ranges);
        Cuts = MapCuts(Cuts);
        ManualCuts = MapCuts(ManualCuts);
        FixedSections = FixedSections.Select(section => new FixedSection(Map(section.Start, out _), Map(section.End, out _)))
            .Where(section => section.Start < section.End).ToList();
        Chapters = NormalizeChapters(Chapters.Select(chapter =>
        {
            var start = Map(chapter.Start, out var replaced);
            return chapter with { Start = replaced ? -1 : start };
        }), Text.Length);

        void AppendOriginal(int from, int to)
        {
            while (voiceIndex < Voices.Count && Voices[voiceIndex].Start < to)
            {
                var range = Voices[voiceIndex];
                var start = Math.Max(from, range.Start);
                var end = Math.Min(to, range.End);
                if (start < end) ranges.Add(range with { Start = result.Length + start - from, Length = end - start });
                if (range.End > to) break;
                voiceIndex++;
            }
            result.Append(source.AsSpan(from, to - from));
        }

        List<int> MapCuts(List<int> cuts)
        {
            var mapped = new HashSet<int>();
            foreach (var cut in cuts)
            {
                var position = Map(cut, out var replaced);
                if (!replaced && position > 0 && position < Text.Length) mapped.Add(position);
            }
            return mapped.ToList();
        }

        int Map(int offset, out bool replaced)
        {
            var match = starts.BinarySearch(offset);
            var preceding = match < 0 ? ~match : match;
            replaced = match < 0 && preceding > 0 && offset < starts[preceding - 1] + length;
            return (replaced ? starts[preceding - 1] + length : offset) + preceding * delta;
        }
    }

    private void ReplaceText(string replacement, int start, int oldEnd, int newEnd, bool attachToPrevious = false)
    {
        var delta = newEnd - oldEnd;
        var ranges = new List<VoiceRange>();
        foreach (var range in Voices)
        {
            if (range.End <= start)
                ranges.Add(attachToPrevious && range.End == start ? range with { Length = range.Length + delta } : range);
            else if (range.Start >= oldEnd) ranges.Add(range with { Start = range.Start + delta });
            else
            {
                var left = range.Start < start;
                var right = range.End > oldEnd;
                if (left && right) ranges.Add(range with { Length = range.Length + delta });
                else if (left) ranges.Add(range with { Length = start - range.Start });
                else if (right) ranges.Add(range with { Start = newEnd, Length = range.End - oldEnd });
            }
        }
        Text = replacement;
        Voices = Merge(ranges);
        Cuts = AdjustCuts(Cuts);
        ManualCuts = AdjustCuts(ManualCuts);
        FixedSections = FixedSections.Select(section => new FixedSection(Adjust(section.Start), Adjust(section.End)))
            .Where(section => section.Start < section.End).ToList();
        Chapters = NormalizeChapters(Chapters.Where(chapter => chapter.Start <= start || chapter.Start >= oldEnd)
            .Select(chapter => chapter with { Start = Adjust(chapter.Start) }), Text.Length);

        List<int> AdjustCuts(List<int> cuts) => cuts.Where(cut => cut <= start || cut >= oldEnd)
            .Select(cut => StaysBeforeEdit(cut) ? cut : cut + delta).Where(cut => cut > 0 && cut < Text.Length).Distinct().ToList();
        int Adjust(int offset) => StaysBeforeEdit(offset) ? offset : offset >= oldEnd ? offset + delta : newEnd;
        bool StaysBeforeEdit(int offset) => offset < start || (offset == start && !attachToPrevious);
    }

    private static List<ProjectChapter> NormalizeChapters(IEnumerable<ProjectChapter> chapters, int length) =>
        chapters.Where(chapter => chapter.Start >= 0 && chapter.Start < length)
            .GroupBy(chapter => chapter.Start).Select(group => group.Last()).ToList();

    private static List<VoiceRange> Merge(IEnumerable<VoiceRange> ranges)
    {
        var result = new List<VoiceRange>();
        foreach (var range in ranges.OrderBy(item => item.Start))
        {
            if (range.Length == 0 || !range.HasSettings) continue;
            if (result.Count > 0 && result[^1].End == range.Start && result[^1] == (range with { Start = result[^1].Start, Length = result[^1].Length }))
                result[^1] = result[^1] with { Length = result[^1].Length + range.Length };
            else result.Add(range);
        }
        return result;
    }

    public bool RecalculateSegments((int Start, int End)? bounds = null)
    {
        var removedCuts = Cuts.RemoveAll(cut => bounds is not { } scope || (cut > scope.Start && cut < scope.End));
        removedCuts += bounds is { } span ? RemoveFixedSections(span.Start, span.End) : FixedSections.RemoveAll(_ => true);
        if (bounds is { } local) removedCuts += ManualCuts.RemoveAll(cut => cut > local.Start && cut < local.End);
        var merged = CoalesceVoices((left, right) =>
            bounds is not { } scope || (left.End > scope.Start && right.Start < scope.End));
        var changed = removedCuts > 0 || merged.Count != Voices.Count;
        if (changed)
        {
            Voices = merged;
            if (bounds is { } scope)
            {
                AddCut(scope.Start);
                AddCut(scope.End);
            }
        }
        return changed;

    }

    private int RemoveFixedSections(int start, int end)
    {
        var overlapping = FixedSections.Where(section => section.Start < end && section.End > start).ToArray();
        foreach (var section in overlapping)
        {
            FixedSections.Remove(section);
            if (section.Start < start) FixedSections.Add(section with { End = start });
            if (section.End > end) FixedSections.Add(section with { Start = end });
        }
        return overlapping.Length;
    }

    private List<VoiceRange> CoalesceVoices(Func<VoiceRange, VoiceRange, bool> inScope,
        Action<VoiceRange, VoiceRange>? onMerge = null)
    {
        var merged = new List<VoiceRange>();
        var defaults = Defaults;
        foreach (var range in Voices)
        {
            if (merged.Count > 0 && merged[^1] is { Voice: not null } previous && inScope(previous, range) &&
                previous.Resolve(defaults) == range.Resolve(defaults) &&
                !ManualCuts.Any(cut => cut >= previous.End && cut <= range.Start) &&
                Text.AsSpan(previous.End, range.Start - previous.End).IsWhiteSpace())
            {
                onMerge?.Invoke(previous, range);
                merged[^1] = previous with { Length = range.End - previous.Start };
            }
            else merged.Add(range);
        }
        return merged;
    }

    public List<SpeechPart> Parts(bool preferSentences = true)
    {
        var parts = new List<SpeechPart>();
        var repeated = new Dictionary<string, int>();
        var fixedSections = FixedSections.OrderBy(section => section.Start).ToArray();
        var cuts = Cuts.Concat(ManualCuts).Concat(fixedSections.SelectMany(section => new[] { section.Start, section.End }))
            .Where(cut => cut > 0 && cut < Text.Length).Distinct().ToArray();
        Array.Sort(cuts);
        var cutIndex = 0;
        var fixedIndex = 0;
        void Add(int start, int end, SpeechSettings settings)
        {
            while (cutIndex < cuts.Length && cuts[cutIndex] <= start) cutIndex++;
            while (cutIndex < cuts.Length && cuts[cutIndex] < end)
            {
                var cut = cuts[cutIndex++];
                AddChunks(start, cut, settings);
                start = cut;
            }
            AddChunks(start, end, settings);
        }

        void AddChunks(int start, int end, SpeechSettings settings)
        {
            while (fixedIndex < fixedSections.Length && fixedSections[fixedIndex].End <= start) fixedIndex++;
            var fixedLength = fixedIndex < fixedSections.Length && fixedSections[fixedIndex].Start <= start &&
                fixedSections[fixedIndex].End >= end;
            var options = FormattableString.Invariant($"{settings.Compact}|{settings.Language}|{settings.Speed:R}");
            if (settings.RussianStress) options += "|ru-stress";
            while (start < end)
            {
                var stop = fixedLength ? end : start + Math.Min(end - start, SegmentLengthLimit);
                if (stop < end)
                {
                    if (char.IsHighSurrogate(Text[stop - 1]) && char.IsLowSurrogate(Text[stop])) stop--;
                    while (stop > start + 1 && IsCombiningMark(Text, stop)) stop--;
                    var sentence = preferSentences ? SentenceBoundary(start, stop, end) : -1;
                    if (sentence > start) stop = sentence;
                    else if (preferSentences)
                    {
                        var wordEnd = stop;
                        while (wordEnd > start && !char.IsWhiteSpace(Text[wordEnd - 1])) wordEnd--;
                        if (wordEnd > start && !Text.AsSpan(start, wordEnd - start).IsWhiteSpace()) stop = wordEnd;
                    }
                    else
                    {
                        var natural = stop;
                        while (natural > start + 80 && !char.IsWhiteSpace(Text[natural - 1])
                               && !".!?。！？;".Contains(Text[natural - 1])) natural--;
                        if (natural > start + 80) stop = natural;
                    }
                }
                var first = start;
                var last = stop;
                while (first < last && char.IsWhiteSpace(Text[first])) first++;
                while (last > first && char.IsWhiteSpace(Text[last - 1])) last--;
                if (last > first)
                {
                    var text = Text[first..last];
                    var hash = Hash($"{options}|{settings.Voice:N}|{text}");
                    var occurrence = repeated.GetValueOrDefault(hash);
                    repeated[hash] = occurrence + 1;
                    parts.Add(new(first, last - first, settings, text, $"{hash}-{occurrence}"));
                }
                start = stop;
            }
        }

        var cursor = 0;
        foreach (var range in Voices)
        {
            Add(cursor, range.Start, Defaults);
            Add(range.Start, range.End, range.Resolve(Defaults));
            cursor = range.End;
        }
        Add(cursor, Text.Length, Defaults);
        return parts;
    }

    private int SentenceBoundary(int start, int limit, int end)
    {
        const string terminators = ".!?…。！？｡";
        const string closers = "\"'”’»›)]}」』】）";
        var boundary = -1;
        for (var index = start; index < limit; index++)
        {
            var mark = Text[index];
            if (!terminators.Contains(mark)) continue;
            var next = index + 1;
            while (next < limit && (terminators.Contains(Text[next]) || closers.Contains(Text[next]))) next++;
            if (next == limit && next < end && (terminators.Contains(Text[next]) || closers.Contains(Text[next]))) break;
            if ((mark == '.' && next == index + 1 && IsAbbreviation(start, index)) ||
                (next < end && !char.IsWhiteSpace(Text[next]) && !("。！？｡".Contains(mark)))) continue;
            boundary = next;
            index = next - 1;
        }
        return boundary;
    }

    private bool IsAbbreviation(int start, int period)
    {
        var wordStart = period;
        while (wordStart > start && char.IsLetter(Text[wordStart - 1])) wordStart--;
        var word = Text.AsSpan(wordStart, period - wordStart);
        if (word.Length == 1) return true;
        return word.Equals("Mr", StringComparison.OrdinalIgnoreCase) || word.Equals("Mrs", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Ms", StringComparison.OrdinalIgnoreCase) || word.Equals("Dr", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("Prof", StringComparison.OrdinalIgnoreCase);
    }

    public void KeepRecordedBoundaries(IReadOnlySet<string> readyKeys)
    {
        if (readyKeys.Count == 0) return;
        var newKeys = Parts().Select(part => part.Key).ToHashSet();
        var ready = Parts(preferSentences: false).Where(part => readyKeys.Contains(part.Key)).ToArray();
        if (ready.All(part => newKeys.Contains(part.Key))) return;
        foreach (var part in ready)
        {
            AddCut(part.Start);
            AddCut(part.Start + part.Length);
        }
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void NormalizeNewlines()
    {
        if (!Text.Contains('\r')) return;
        var offsets = new int[Text.Length + 1];
        var normalized = new StringBuilder(Text.Length);
        for (var index = 0; index < Text.Length; index++)
        {
            offsets[index] = normalized.Length;
            if (Text[index] == '\r') normalized.Append('\n');
            else if (Text[index] != '\n' || index == 0 || Text[index - 1] != '\r') normalized.Append(Text[index]);
        }
        offsets[^1] = normalized.Length;
        Voices = Merge(Voices.Select(range => range with { Start = offsets[range.Start], Length = offsets[range.End] - offsets[range.Start] }));
        Cuts = Cuts.Select(cut => offsets[cut]).Where(cut => cut > 0 && cut < normalized.Length).Distinct().ToList();
        ManualCuts = ManualCuts.Select(cut => offsets[cut]).Where(cut => cut > 0 && cut < normalized.Length).Distinct().ToList();
        FixedSections = FixedSections.Select(section => new FixedSection(offsets[section.Start], offsets[section.End]))
            .Where(section => section.Start < section.End).ToList();
        Chapters = NormalizeChapters(Chapters.Select(chapter => chapter with { Start = offsets[chapter.Start] }), normalized.Length);
        Text = normalized.ToString();
    }

    public static readonly string[] Languages =
        ["Auto", "Russian", "English", "Chinese", "Japanese", "Korean", "German", "French", "Portuguese", "Spanish", "Italian"];

    public static ForgeProject ReadManifest(string json, out bool migratedVersion)
    {
        var project = JsonSerializer.Deserialize<ForgeProject>(json);
        if (project is null || project.Version is < 1 or > 4 || project.Id == Guid.Empty || project.Title is null
            || project.Text is null || project.Voices is null || project.Cuts is null || !double.IsFinite(project.Speed)
            || project.ManualCuts is null || project.FixedSections is null || project.Chapters is null
            || project.Chapters.Any(chapter => chapter is null || chapter.Start < 0 ||
                chapter.Start >= project.Text.Length || string.IsNullOrWhiteSpace(chapter.Title))
            || !project.Chapters.Select(chapter => chapter.Start).SequenceEqual(
                project.Chapters.Select(chapter => chapter.Start).Distinct().Order())
            || project.Cuts.Concat(project.ManualCuts).Any(cut => cut <= 0 || cut >= project.Text.Length)
            || project.FixedSections.Any(section => section is null || section.Start < 0 ||
                section.End <= section.Start || section.End > project.Text.Length)
            || !Languages.Contains(project.Language) || project.Speed is < 0.5 or > 2)
            throw new InvalidDataException(Localization.L("InvalidProject"));
        var fixedEnd = 0;
        foreach (var section in project.FixedSections.OrderBy(section => section.Start))
        {
            if (section.Start < fixedEnd) throw new InvalidDataException(Localization.L("InvalidProject"));
            fixedEnd = section.End;
        }
        var cursor = 0;
        foreach (var range in project.Voices)
        {
            if (range is null || range.Start < cursor || range.Start > project.Text.Length || range.Length <= 0
                || range.Length > project.Text.Length - range.Start || range.Voice == Guid.Empty
                || (range.Language is not null && !Languages.Contains(range.Language))
                || (range.Speed is { } speed && (!double.IsFinite(speed) || speed is < 0.5 or > 2)))
                throw new InvalidDataException(Localization.L("InvalidProject"));
            cursor = range.End;
        }
        migratedVersion = project.Version < 4;
        if (project.Version < 3)
        {
            using var legacy = JsonDocument.Parse(json);
            if (legacy.RootElement.TryGetProperty("DefaultVoice", out var value) && value.ValueKind == JsonValueKind.String &&
                value.TryGetGuid(out var voice) && voice != Guid.Empty)
            {
                var migrated = new List<VoiceRange>();
                cursor = 0;
                foreach (var range in project.Voices)
                {
                    if (range.Start > cursor) migrated.Add(new(cursor, range.Start - cursor, voice));
                    migrated.Add(range with { Voice = range.Voice ?? voice });
                    cursor = range.End;
                }
                if (cursor < project.Text.Length) migrated.Add(new(cursor, project.Text.Length - cursor, voice));
                project.Voices = migrated;
                project.Cuts = project.Cuts.Concat(migrated.Select(range => range.Start)).Where(cut => cut > 0).Distinct().ToList();
            }
        }
        project.Version = 4;
        return project;
    }
}
