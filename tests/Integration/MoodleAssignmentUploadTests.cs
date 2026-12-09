using Microsoft.Playwright;
using Wawshni.Bot.Moodle;
using Xunit;

namespace Wawshni.Bot.Tests.Integration;

public sealed class MoodleAssignmentUploadTests
{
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
                  window.staged.push([file.name, file.type, file.size]);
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

        var error = await MoodleBrowserService.UploadAssignmentFilesAsync(page,
            [new("project.zip", null, [80, 75, 3, 4]), new("report.pdf", "application/pdf", [37, 80, 68, 70])],
            CancellationToken.None);

        Assert.Null(error);
        Assert.Equal("""[["project.zip","application/zip",4],["report.pdf","application/pdf",4]]""",
            await page.EvaluateAsync<string>("JSON.stringify(window.staged)"));
    }
}
