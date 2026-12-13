using System.IO.Compression;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wawshni.Bot.Services;
using Xunit;

namespace Wawshni.Bot.Tests;

public class StudyDocumentTests
{
    [Fact]
    public void Accepts_twenty_MiB_Pdf_and_rejects_one_byte_over()
    {
        var pdf = new byte[20 * 1024 * 1024];
        "%PDF-1.7"u8.CopyTo(pdf);
        Assert.Same(pdf, StudyDocument.Read(pdf, true).Pdf);
        Array.Resize(ref pdf, pdf.Length + 1);
        Assert.Throws<InvalidDataException>(() => StudyDocument.Read(pdf, true));
    }

    [Fact]
    public void Extracts_text_across_Word_runs_and_paragraphs()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var media = zip.CreateEntry("word/media/image.png", CompressionLevel.NoCompression).Open())
                media.Write(new byte[8 * 1024 * 1024]);
            using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open());
            writer.Write("""<w:document xmlns:w="urn:word"><w:body><w:p><w:r><w:t>الفصل </w:t></w:r><w:r><w:t>الأول</w:t></w:r></w:p><w:p><w:t>المقدمة</w:t></w:p></w:body></w:document>""");
        }
        Assert.True(stream.Length > 8 * 1024 * 1024);
        Assert.Equal("الفصل الأول" + Environment.NewLine + "المقدمة", StudyDocument.Read(stream.ToArray(), false).WordText);
        Assert.Throws<InvalidDataException>(() => StudyDocument.Read(stream.ToArray(), true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Followups_include_original_source_only_for_its_owner_until_reset(bool pdf)
    {
        var transport = new CaptureHandler();
        using var client = new HttpClient(transport);
        var service = new GeminiChatService(client, Options.Create(new GoogleAiOptions { Enabled = true, ApiKey = "fixture" }),
            Options.Create(new BotContactOptions()), NullLogger<GeminiChatService>.Instance);
        var source = pdf ? StudyDocument.Read("%PDF-Example"u8.ToArray(), true) : new StudyDocument("OriginalSource", null);
        var marker = pdf ? Convert.ToBase64String(source.Pdf!) : "OriginalSource";
        Assert.Equal(GeminiReplyKind.Success, (await service.ReplyWithDocumentAsync(123, "summarize", source, default)).Kind);
        Assert.Contains(marker, transport.Payload);
        await service.ReplyAsync(456, "question", default);
        Assert.DoesNotContain(marker, transport.Payload);
        await service.ReplyAsync(123, "explain section two", default);
        Assert.Contains(marker, transport.Payload);
        await service.ResetAsync(123, default);
        await service.ReplyAsync(123, "question", default);
        Assert.DoesNotContain(marker, transport.Payload);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string Payload { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Payload = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"answer"}]}}]}""") };
        }
    }
}
