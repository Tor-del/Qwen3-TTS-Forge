using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal sealed record ImportedSection(string? Title, string Text);

internal static class BookImport
{
    private const int MaxDocumentSize = 32 * 1024 * 1024;
    private const int MaxArchiveText = 128 * 1024 * 1024;
    private static readonly Uri ArchiveRoot = new("https://book.invalid/");
    private static readonly Regex HtmlEntity = new(@"&(?!(?:amp|lt|gt|quot|apos);)[A-Za-z][A-Za-z0-9]+;");
    private static readonly Regex MarkdownHeading = new(@"^ {0,3}#{1,3}[ \t]+([^\n]+)$", RegexOptions.Multiline);
    private static readonly HashSet<string> ParagraphElements =
    [
        "p", "div", "section", "article", "blockquote", "title", "subtitle", "epigraph", "stanza", "poem",
        "text-author", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "hr", "empty-line"
    ];

    public static List<ImportedSection> Read(string path, CancellationToken token)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = File.OpenRead(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        List<ImportedSection> sections;
        if (extension is ".epub" or ".zip" or ".fbz")
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var book = new ArchiveReader(archive, token);
            if (extension == ".epub") sections = ReadEpub(book, token);
            else
            {
                var files = archive.Entries.Where(entry => entry.Name.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (files.Length != 1) throw InvalidBook();
                sections = ReadFb2(book.Read(files[0].FullName), token);
            }
        }
        else
        {
            CheckSize(stream.Length);
            if (extension == ".fb2") sections = ReadFb2(ReadXml(stream, stream.Length), token);
            else if (extension is ".txt" or ".md")
            {
                var plain = ReadCharacters(stream, stream.Length, token).Replace("\r\n", "\n").Replace('\r', '\n')
                    .Replace('\u2028', '\n').Replace('\u2029', '\n');
                if (plain.Any(character => char.IsControl(character) && character is not ('\n' or '\t')))
                    plain = string.Concat(plain.Where(character => !char.IsControl(character) || character is '\n' or '\t'));
                sections = extension == ".md" ? ReadMarkdown(plain) : [new(null, plain)];
            }
            else throw InvalidBook();
        }
        token.ThrowIfCancellationRequested();
        sections.RemoveAll(section => string.IsNullOrWhiteSpace(section.Text));
        if (sections.Count == 0)
            throw new InvalidDataException(L("ImportNoText"));
        if (sections.Sum(section => (long)section.Text.Length + 2) > MaxDocumentSize)
            throw new InvalidDataException(L("ImportTooLarge"));
        return sections;
    }

    private static List<ImportedSection> ReadMarkdown(string text)
    {
        var headings = MarkdownHeading.Matches(text).Cast<Match>().ToArray();
        if (headings.Length == 0) return [new(null, text)];
        var result = new List<ImportedSection>();
        var introduction = text[..headings[0].Index];
        if (!string.IsNullOrWhiteSpace(introduction)) result.Add(new(null, introduction));
        for (var index = 0; index < headings.Length; index++)
        {
            var start = index == 0 && result.Count == 0 ? 0 : headings[index].Index;
            var end = index + 1 == headings.Length ? text.Length : headings[index + 1].Index;
            var heading = CleanTitle(headings[index].Groups[1].Value.Trim().TrimEnd('#'));
            result.Add(new(heading, text[start..end]));
        }
        return result;
    }

    private static List<ImportedSection> ReadFb2(XDocument document, CancellationToken token)
    {
        if (document.Root is not { Name.LocalName: "FictionBook" } root) throw InvalidBook();
        var sections = new List<ImportedSection>();
        foreach (var body in root.Elements().Where(element => element.Name.LocalName == "body"))
        {
            if ((body.Attribute("name")?.Value.ToLowerInvariant()) is "notes" or "comments" or "footnotes") continue;
            ReadSection(body, 0);
        }
        return sections;

        void ReadSection(XElement element, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 128) throw InvalidBook();
            var title = CleanTitle(Child(element, "title")?.Value);
            var text = new TextCollector(token);
            foreach (var child in element.Elements())
            {
                if (child.Name.LocalName == "section")
                {
                    Flush();
                    ReadSection(child, depth + 1);
                }
                else text.Append(child, _ => { });
            }
            Flush();

            void Flush()
            {
                var content = text.Text.Trim();
                if (content.Length > 0) sections.Add(new(title, content));
                title = null;
                text = new TextCollector(token);
            }
        }
    }

    private static List<ImportedSection> ReadEpub(ArchiveReader book, CancellationToken token)
    {
        var container = book.Read("META-INF/container.xml");
        var packagePath = container.Descendants().FirstOrDefault(element => element.Name.LocalName == "rootfile")
            ?.Attribute("full-path")?.Value;
        if (string.IsNullOrEmpty(packagePath)) throw InvalidBook();
        var package = book.Read(packagePath).Root ?? throw InvalidBook();
        var manifest = Child(package, "manifest") ?? throw InvalidBook();
        var spine = Child(package, "spine") ?? throw InvalidBook();
        var entries = manifest.Elements().Where(element => element.Attribute("id") is not null)
            .ToDictionary(element => element.Attribute("id")!.Value);
        var navigation = manifest.Elements().FirstOrDefault(element => HasWord(element.Attribute("properties")?.Value, "nav"));
        var navId = spine.Attribute("toc")?.Value;
        var labels = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (navigation is not null) ReadContents(navigation, ncx: false);
        else if (navId is not null && entries.TryGetValue(navId, out var ncx)) ReadContents(ncx, ncx: true);
        var guide = Child(package, "guide");
        var frontMatter = (guide?.Elements() ?? []).Where(element => element.Attribute("type")?.Value is "toc" or "cover" or "copyright-page")
            .Select(element => Resolve(packagePath, element.Attribute("href")?.Value))
            .Where(target => target is { Anchor.Length: 0 }).Select(target => target!.Value.Path).ToHashSet(StringComparer.Ordinal);

        var sections = new List<ImportedSection>();
        foreach (var item in spine.Elements().Where(element => element.Name.LocalName == "itemref"))
        {
            token.ThrowIfCancellationRequested();
            var id = item.Attribute("idref")?.Value;
            if (id is null || item.Attribute("linear")?.Value == "no" || !entries.TryGetValue(id, out var entry) ||
                entry == navigation || entry.Attribute("media-type")?.Value is not ("application/xhtml+xml" or "text/html") ||
                Resolve(packagePath, entry.Attribute("href")?.Value) is not { } target || frontMatter.Contains(target.Path)) continue;

            var html = book.Read(target.Path, html: true);
            var body = html.Descendants().FirstOrDefault(element => element.Name.LocalName == "body");
            if (body is null) continue;
            labels.TryGetValue(target.Path, out var links);
            var markers = new List<(int Start, string Title)>();
            var collector = new TextCollector(token);
            var seen = new HashSet<string>();
            if (links?.TryGetValue("", out var documentTitle) == true)
                markers.Add((0, documentTitle));
            collector.Append(body, element =>
            {
                var anchor = element.Attribute("id")?.Value ?? element.Attribute("name")?.Value;
                if (anchor is not null && links?.TryGetValue(anchor, out var title) == true && seen.Add(anchor))
                    markers.Add((collector.Length, title));
                else if (links is null && element.Name.LocalName is ("h1" or "h2") && CleanTitle(element.Value) is { } heading)
                    markers.Add((collector.Length, heading));
            });
            var text = collector.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var chapters = markers.GroupBy(marker => marker.Start).Select(group => group.Last()).ToArray();
            if (chapters.Length == 0)
            {
                var title = links?.Values.FirstOrDefault() ?? CleanTitle(html.Descendants()
                    .FirstOrDefault(element => element.Name.LocalName == "title")?.Value);
                sections.Add(new(title, text.Trim()));
                continue;
            }
            for (var index = 0; index < chapters.Length; index++)
            {
                var begin = index == 0 ? 0 : chapters[index].Start;
                var end = index + 1 == chapters.Length ? text.Length : chapters[index + 1].Start;
                var content = text[begin..end].Trim();
                if (content.Length > 0) sections.Add(new(chapters[index].Title, content));
            }
        }
        return sections;

        void ReadContents(XElement entry, bool ncx)
        {
            if (Resolve(packagePath, entry.Attribute("href")?.Value) is not { } path) return;
            var document = book.Read(path.Path, html: !ncx);
            var contents = document.Descendants().FirstOrDefault(element => ncx
                ? element.Name.LocalName == "navMap"
                : element.Name.LocalName == "nav" && HasWord(SemanticType(element), "toc"));
            if (contents is null) return;
            foreach (var link in contents.Descendants().Where(element => element.Name.LocalName == (ncx ? "navPoint" : "a")))
            {
                var href = ncx ? Child(link, "content")?.Attribute("src")?.Value : link.Attribute("href")?.Value;
                var title = CleanTitle(ncx ? Child(link, "navLabel")?.Value : link.Value);
                if (title is null || Resolve(path.Path, href) is not { } target) continue;
                if (!labels.TryGetValue(target.Path, out var anchors)) labels[target.Path] = anchors = new(StringComparer.Ordinal);
                anchors.TryAdd(target.Anchor, title);
            }
        }
    }

    private static (string Path, string Anchor)? Resolve(string from, string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        if (!Uri.TryCreate(ArchiveRoot, from, out var basis) || !Uri.TryCreate(basis, href, out var uri)
            || uri.Scheme != ArchiveRoot.Scheme || uri.Authority != ArchiveRoot.Authority) return null;
        return (Uri.UnescapeDataString(uri.AbsolutePath[1..]), Uri.UnescapeDataString(uri.Fragment.TrimStart('#')));
    }

    private static XElement? Child(XContainer element, string name) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == name);

    private static string? SemanticType(XElement element) => element.Attributes()
        .FirstOrDefault(attribute => attribute.Name.LocalName == "type"
            && attribute.Name.NamespaceName == "http://www.idpf.org/2007/ops")?.Value;

    private static bool HasWord(string? value, string word) =>
        value?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(word, StringComparer.OrdinalIgnoreCase) == true;

    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var clean = Regex.Replace(title.Trim(), @"\s+", " ");
        return clean.Length > 180 ? clean[..StringInfoBoundary(clean, 179)] + "…" : clean;
    }

    private static int StringInfoBoundary(string text, int limit) =>
        char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;

    private static XmlReaderSettings XmlOptions(long length) => new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = Math.Clamp(length, 1, MaxDocumentSize)
    };

    private static XDocument ReadXml(Stream stream, long length)
    {
        using var xml = XmlReader.Create(stream, XmlOptions(length));
        return XDocument.Load(xml, LoadOptions.PreserveWhitespace);
    }

    private static string ReadCharacters(Stream stream, long limit, CancellationToken token)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var buffer = new char[16384];
        var text = new StringBuilder();
        int count;
        while ((count = reader.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (text.Length + count > limit) throw InvalidBook();
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static InvalidDataException InvalidBook() => new(L("InvalidBookImport"));

    private static void CheckSize(long size)
    {
        if (size > MaxDocumentSize) throw new InvalidDataException(L("ImportTooLarge"));
    }

    private sealed class ArchiveReader
    {
        private readonly ZipArchive archive;
        private readonly CancellationToken token;
        private readonly HashSet<string> encrypted = new(StringComparer.Ordinal);
        private long bytesRead;

        public ArchiveReader(ZipArchive archive, CancellationToken token)
        {
            this.archive = archive;
            this.token = token;
            if (archive.GetEntry("META-INF/encryption.xml") is null) return;
            var encryption = Read("META-INF/encryption.xml");
            foreach (var item in encryption.Descendants().Where(element => element.Name.LocalName == "CipherReference"))
            {
                if (Resolve("/", item.Attribute("URI")?.Value) is { } target) encrypted.Add(target.Path);
            }
        }

        public XDocument Read(string path, bool html = false)
        {
            token.ThrowIfCancellationRequested();
            if (encrypted.Contains(path)) throw new InvalidDataException(L("ImportProtectedBook"));
            var entry = archive.GetEntry(path) ?? throw InvalidBook();
            CheckSize(entry.Length);
            bytesRead += entry.Length;
            if (bytesRead > MaxArchiveText) throw new InvalidDataException(L("ImportTooLarge"));
            using var stream = entry.Open();
            if (!html) return ReadXml(stream, entry.Length);
            var source = HtmlEntity.Replace(ReadCharacters(stream, entry.Length, token), match =>
            {
                var decoded = WebUtility.HtmlDecode(match.Value);
                return decoded == match.Value ? decoded : string.Concat(decoded.EnumerateRunes()
                    .Select(rune => $"&#{rune.Value};"));
            });
            using var buffer = new StringReader(source);
            using var xml = XmlReader.Create(buffer, XmlOptions(MaxDocumentSize));
            return XDocument.Load(xml, LoadOptions.PreserveWhitespace);
        }
    }

    private sealed class TextCollector(CancellationToken token)
    {
        private readonly StringBuilder text = new();
        public int Length => text.Length;
        public string Text => text.ToString();

        public void Append(XElement root, Action<XElement> bookmark)
        {
            var stack = new Stack<(XNode Node, bool Ending)>();
            stack.Push((root, false));
            while (stack.TryPop(out var item))
            {
                token.ThrowIfCancellationRequested();
                if (item.Node is XText value) AddText(value.Value);
                else if (item.Node is XElement element)
                {
                    var name = element.Name.LocalName;
                    var breaks = ParagraphElements.Contains(name) ? 2 : name is "br" or "v" ? 1 : 0;
                    if (item.Ending) { AddBreak(breaks); continue; }
                    var type = SemanticType(element);
                    var role = element.Attribute("role")?.Value;
                    if (name is "script" or "style" or "nav" or "svg" or "img" or "binary" or "rt" or "rp" ||
                        HasWord(type, "toc") || HasWord(type, "footnote") || HasWord(type, "footnotes") ||
                        HasWord(type, "endnote") || HasWord(type, "endnotes") || HasWord(type, "noteref") ||
                        HasWord(type, "cover") || HasWord(type, "copyright-page") ||
                        HasWord(type, "pagebreak") || role is "doc-footnote" or "doc-endnote" or "doc-noteref" or "doc-pagebreak"
                        || (name == "a" && element.Attribute("type")?.Value == "note")) continue;
                    AddBreak(breaks);
                    bookmark(element);
                    if (name is "td" or "th") AddText(" ");
                    stack.Push((element, true));
                    for (var node = element.LastNode; node is not null; node = node.PreviousNode) stack.Push((node, false));
                }
            }
        }

        private void AddText(string value)
        {
            foreach (var character in value)
            {
                if (!char.IsWhiteSpace(character)) text.Append(character);
                else if (text.Length > 0 && !char.IsWhiteSpace(text[^1])) text.Append(' ');
            }
        }

        private void AddBreak(int count)
        {
            if (count == 0 || text.Length == 0) return;
            if (text[^1] == ' ') text.Length--;
            var existing = 0;
            while (existing < text.Length && existing < count && text[text.Length - 1 - existing] == '\n') existing++;
            text.Append('\n', count - existing);
        }
    }
}
