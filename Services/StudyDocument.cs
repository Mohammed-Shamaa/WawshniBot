using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Wawshni.Bot.Services;

internal sealed record StudyDocument(string? WordText, byte[]? Pdf)
{
    internal static int MaxBytes(bool pdf) => (pdf ? 8 : 20) * 1024 * 1024;

    internal static StudyDocument Read(byte[] data, bool pdf)
    {
        if (data.Length == 0 || data.Length > MaxBytes(pdf)) throw new InvalidDataException();
        if (pdf)
        {
            if (!data.AsSpan().StartsWith("%PDF-"u8)) throw new InvalidDataException();
            return new(null, data);
        }
        using var archive = new ZipArchive(new MemoryStream(data, writable: false));
        var entry = archive.GetEntry("word/document.xml");
        if (entry == null || entry.Length > 4 * 1024 * 1024) throw new InvalidDataException();
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
        });
        var body = XDocument.Load(reader).Root;
        if (body?.Name.LocalName != "document") throw new InvalidDataException();
        var w = body.Name.Namespace;
        var text = new StringBuilder();
        foreach (var paragraph in body.Descendants(w + "p"))
        {
            foreach (var node in paragraph.Descendants())
            {
                if (node.Name == w + "t") text.Append(node.Value);
                else if (node.Name == w + "tab") text.Append('\t');
                else if (node.Name == w + "br") text.AppendLine();
            }
            text.AppendLine();
            if (text.Length > 160_000) throw new InvalidDataException();
        }
        var result = text.ToString().Trim();
        if (result.Length == 0) throw new InvalidDataException();
        return new(result, null);
    }
}
