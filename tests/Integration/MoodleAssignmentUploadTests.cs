using Microsoft.Playwright;
using Wawshni.Bot.Moodle;
using Xunit;

namespace Wawshni.Bot.Tests.Integration;

public sealed class MoodleAssignmentUploadTests
{
    [Theory]
    [InlineData("Download", "Delete")]
    [InlineData("التنزيل", "حذف")]
    public async Task Finds_localized_file_actions_inside_the_dialog(string download, string delete)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("MOODLE_TEST_BROWSER_CHANNEL")
        });
        var page = await browser.NewPageAsync();
        await page.SetContentAsync($"""
            <button>{delete}</button>
            <div role="dialog" aria-label="Edit">
                <button>{download}</button>
                <button>{delete}</button>
            </div>
            """);
        await page.EvaluateAsync("""
            () => {
                const [download, remove] = document.querySelectorAll('[role=dialog] button');
                download.onclick = () => {
                    const a = document.createElement('a');
                    a.download = 'sample.txt';
                    a.href = URL.createObjectURL(new Blob(['fixture']));
                    a.click();
                };
                remove.onclick = () => document.querySelector('[role=dialog]').remove();
            }
            """);
        var received = await page.RunAndWaitForDownloadAsync(() =>
            MoodleBrowserService.SubmissionFileAction(page, ".fp-file-download", "Download|التنزيل|تنزيل").ClickAsync());
        Assert.Equal("sample.txt", received.SuggestedFilename);
        Assert.Equal("fixture", await File.ReadAllTextAsync((await received.PathAsync())!));
        await MoodleBrowserService.SubmissionFileAction(page, ".fp-file-delete", "Delete|حذف").ClickAsync();
        Assert.Equal(0, await page.GetByRole(AriaRole.Dialog).CountAsync());
        Assert.Equal(1, await page.GetByText(delete, new() { Exact = true }).CountAsync());
    }

    [Theory]
    [InlineData("assign", "الصفحة التالية")]
    [InlineData("quiz", "Next page")]
    public async Task Reads_activity_overview_and_ignores_disabled_next_page(string module, string next)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("MOODLE_TEST_BROWSER_CHANNEL")
        });
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/course/overview.php*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html; charset=utf-8",
            Body = $"""
                <div id="course-overview-page">
                  <button aria-controls="{module}_overview" aria-expanded="false"
                    onclick="document.querySelector('section').hidden=false;document.querySelector('i').remove()">+</button>
                  <section hidden id="{module}_overview"><i data-region="loading-icon-container"></i>
                    <a href="/mod/{module}/view.php?id=55">Activity</a></section>
                </div>
                <nav><li class="disabled"><a href="#" aria-label="{next}">Next</a></li></nav>
                """
        }));
        await page.GotoAsync("https://moodle.example/course/overview.php?id=3");
        Assert.Null(await MoodleBrowserService.PrepareActivityOverviewAsync(page, 4, module));
        Assert.True(await MoodleBrowserService.PrepareActivityOverviewAsync(page, 3, module == "quiz" ? "assign" : "quiz"));
        Assert.False(await MoodleBrowserService.PrepareActivityOverviewAsync(page, 3, module));
        Assert.True(await page.GetByText("Activity").IsVisibleAsync());
        Assert.Equal(0, await page.Locator(MoodleBrowserService.CourseNextSelector).CountAsync());
        await page.Locator("li").EvaluateAsync("e => e.classList.remove('disabled')");
        Assert.Equal(1, await page.Locator(MoodleBrowserService.CourseNextSelector).CountAsync());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Stages_zip_and_pdf_together_in_one_draft(bool supportsDrop, bool uploadAlreadyOpen)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("MOODLE_TEST_BROWSER_CHANNEL")
        });
        var page = await browser.NewPageAsync();
        page.SetDefaultTimeout(5_000);
        await page.SetContentAsync("""
            <form><div class="filemanager">
              <button class="fp-btn-add" type="button">+</button>
              <div class="filemanager-container" style="min-height:100px">
                <div class="dndupload-target" hidden>Drop files here</div>
                <div class="fp-content"></div>
              </div>
            </div><button type="submit" name="submitbutton">حفظ التغييرات</button></form>
            <div class="file-picker" hidden>
              <button class="fp-repo"><img src="/theme/image.php/boost/repository_upload/1/icon">إرفاق</button>
              <div class="upload" hidden>
                <input type="file"><button class="fp-upload-btn">رفع هذا الملف</button>
              </div>
            </div>
            """);
        await page.EvaluateAsync("""
            ({supportsDrop, uploadAlreadyOpen}) => {
              const container = document.querySelector('.filemanager-container');
              const picker = document.querySelector('.file-picker');
              const upload = picker.querySelector('.upload');
              window.staged = [];
              function stage(files) {
                for (const file of files) {
                  window.staged.push(file);
                  const label = document.createElement('span');
                  label.className = 'fp-filename';
                  label.textContent = file.name;
                  container.querySelector('.fp-content').append(label);
                }
              }
              document.querySelector('.fp-btn-add').onclick = () => {
                picker.hidden = false;
                upload.hidden = !uploadAlreadyOpen;
                picker.querySelector('.fp-repo').hidden = uploadAlreadyOpen;
              };
              picker.querySelector('.fp-repo').onclick = () => upload.hidden = false;
              picker.querySelector('.fp-upload-btn').onclick = () => {
                stage(upload.querySelector('input').files);
                picker.hidden = true;
              };
              if (supportsDrop) {
                document.body.classList.add('dndsupported');
                container.ondragover = event => event.preventDefault();
                container.ondrop = event => {
                  event.preventDefault();
                  stage(event.dataTransfer.files);
                };
              }
            }
            """, new { supportsDrop, uploadAlreadyOpen });

        var zip = new byte[8 * 1024 * 1024 + 512 * 1024];
        zip[0] = 80;
        zip[^1] = 75;
        using var uploadFiles = new MoodleBrowserService.AssignmentUploadFiles();
        var paths = await uploadFiles.WriteAsync(
            [new("project.zip", null, zip), new("report.pdf", "application/pdf", [37, 80, 68, 70])],
            CancellationToken.None);
        var error = await MoodleBrowserService.UploadAssignmentFilesAsync(page, paths, CancellationToken.None);

        Assert.Null(error);
        Assert.Equal("""[["project.zip",8912896,80,75],["report.pdf",4,37,70]]""",
            await page.EvaluateAsync<string>("""
                async () => JSON.stringify(await Promise.all(window.staged.map(async file => {
                  const first = new Uint8Array(await file.slice(0, 1).arrayBuffer())[0];
                  const last = new Uint8Array(await file.slice(-1).arrayBuffer())[0];
                  return [file.name, file.size, first, last];
                })))
                """));
    }
}
