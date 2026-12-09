using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Wawshni.Bot.Moodle;

public enum MoodleLinkResultKind { Success, InvalidCredentials, ChallengeRequired, IdentityUnverified, NotConfigured, Unavailable, Expired, NoCourses, CoursesNotDetected, UnexpectedRedirect, DashboardRedirect }
public sealed record MoodleLinkResult(MoodleLinkResultKind Kind, IReadOnlyList<string> Courses, bool CoursesRetrieved);
public sealed record MoodleStatusResult(bool Connected, bool Expired, bool Unavailable = false);

/// <summary>Runs short-lived Chromium contexts only for account linking and Moodle commands.</summary>
public sealed class MoodleBrowserService(
    IOptions<MoodleOptions> options,
    MoodleSessionRepository sessions,
    MoodleSessionCrypto crypto,
    ILogger<MoodleBrowserService> logger)
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _userLocks = new();
    private readonly ConcurrentDictionary<MoodleReadCacheKey, MoodleReadCacheEntry> _readCache = new();
    private static readonly TimeSpan CourseListCacheLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AssignmentCacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuizCacheLifetime = TimeSpan.FromSeconds(30);

    private readonly record struct MoodleReadCacheKey(long UserId, long SessionUpdatedTicks, string Operation, int CourseId);
    private sealed record MoodleReadCacheEntry(object Value, DateTimeOffset ExpiresAt);

    private static MoodleReadCacheKey CacheKey(StoredMoodleSession session, string operation, int courseId = -1) =>
        new(session.TelegramUserId, session.UpdatedAt.UtcDateTime.Ticks, operation, courseId);

    private bool TryGetReadCache<T>(StoredMoodleSession session, string operation, int courseId, out T? value)
    {
        var key = CacheKey(session, operation, courseId);
        if (_readCache.TryGetValue(key, out var entry))
        {
            if (entry.ExpiresAt > DateTimeOffset.UtcNow && entry.Value is T cached)
            {
                value = cached;
                logger.LogDebug("Using short-lived Moodle read cache for operation {Operation} and course {CourseId}.", operation, courseId);
                return true;
            }
            _readCache.TryRemove(key, out _);
        }
        value = default;
        return false;
    }

    private void StoreReadCache<T>(StoredMoodleSession session, string operation, int courseId, T value, TimeSpan lifetime)
    {
        _readCache[CacheKey(session, operation, courseId)] = new MoodleReadCacheEntry(value!, DateTimeOffset.UtcNow.Add(lifetime));
        if (_readCache.Count <= 512) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, entry) in _readCache)
            if (entry.ExpiresAt <= now) _readCache.TryRemove(key, out _);
    }

    private void InvalidateReadCache(long telegramUserId)
    {
        foreach (var key in _readCache.Keys)
            if (key.UserId == telegramUserId) _readCache.TryRemove(key, out _);
    }

    public async Task<MoodleLinkResult> LinkAsync(long telegramUserId, string studentId, string password, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        var stage = "browser-initialization";
        try
        {
            if (string.IsNullOrWhiteSpace(options.Value.SessionEncryptionKey)) return new(MoodleLinkResultKind.NotConfigured, [], false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var loginTimeoutMs = Math.Clamp(options.Value.LoginTimeoutSeconds, 15, 120) * 1000;
            timeout.CancelAfter(TimeSpan.FromMilliseconds(loginTimeoutMs));
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args = ["--no-sandbox", "--disable-dev-shm-usage"]
            });
            var context = await browser.NewContextAsync();
            try
            {
                var page = await context.NewPageAsync();
                page.SetDefaultTimeout(20_000);
                page.SetDefaultNavigationTimeout(loginTimeoutMs);
                stage = "login-page-navigation";
                await page.GotoAsync(new Uri(options.Value.BaseUrl, "login/index.php").ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = loginTimeoutMs });
                if (!IsUniversityHost(page.Url)) return new(MoodleLinkResultKind.Unavailable, [], false);
                stage = "sso-link-discovery";
                var sso = page.Locator("a[href*='/auth/saml2/login.php']");
                if (await sso.CountAsync() == 0)
                    return new(MoodleLinkResultKind.Unavailable, [], false);
                stage = "sso-navigation";
                await sso.First.ClickAsync();
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = loginTimeoutMs }).ContinueOnTimeout();
                if (!IsUniversityHost(page.Url)) return new(MoodleLinkResultKind.Unavailable, [], false);
                if (await HasInteractiveChallengeAsync(page)) return new(MoodleLinkResultKind.ChallengeRequired, [], false);

                stage = "credential-form-discovery";
                var passwordInput = page.Locator("input[type='password']").First;
                if (await page.Locator("input[type='password']").CountAsync() == 0)
                    return new(MoodleLinkResultKind.Unavailable, [], false);
                var usernameInput = page.Locator("input#username, input[name='username'], input[name*='user' i], input[type='email'], input[type='text']").First;
                if (await page.Locator("input#username, input[name='username'], input[name*='user' i], input[type='email'], input[type='text']").CountAsync() == 0)
                    return new(MoodleLinkResultKind.Unavailable, [], false);
                stage = "credential-form-submit";
                await usernameInput.FillAsync(studentId);
                await passwordInput.FillAsync(password);
                var submit = page.Locator("button[type='submit'], input[type='submit']").First;
                if (await page.Locator("button[type='submit'], input[type='submit']").CountAsync() == 0)
                    return new(MoodleLinkResultKind.Unavailable, [], false);
                await submit.ClickAsync();
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = loginTimeoutMs }).ContinueOnTimeout();
                if (!IsUniversityHost(page.Url)) return new(MoodleLinkResultKind.Unavailable, [], false);
                if (await HasInteractiveChallengeAsync(page)) return new(MoodleLinkResultKind.ChallengeRequired, [], false);

                stage = "authenticated-profile-validation";
                var profileUrl = new Uri(options.Value.BaseUrl, "user/profile.php");
                await page.GotoAsync(profileUrl.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = loginTimeoutMs });
                // This context starts without cookies, and the student ID above was submitted to the IUG login form.
                // Moodle's profile page does not necessarily display usernames, so authenticate via its session marker.
                var authenticated = IsUniversityHost(page.Url)
                    && !page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)
                    && await page.Locator("a[href*='logout'], a[href*='login/logout.php'], #user-menu-toggle, [data-region='user-menu']").CountAsync() > 0;
                if (!authenticated) return new(MoodleLinkResultKind.InvalidCredentials, [], false);

                stage = "session-persistence";
                var state = await context.StorageStateAsync();
                var encrypted = crypto.Encrypt(telegramUserId, state);
                // Moodle navigation may consume the whole interaction timeout. Keep persistence
                // independent so an authenticated session is not discarded because course
                // discovery took too long.
                await sessions.SaveAsync(telegramUserId, studentId, encrypted, cancellationToken);
                InvalidateReadCache(telegramUserId);
                stage = "initial-course-retrieval";
                try { return await ReadCoursesOnPageAsync(page, timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Moodle account was authenticated and its session saved, but initial course retrieval timed out.");
                    return new(MoodleLinkResultKind.Success, [], false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Moodle login succeeded but course retrieval failed ({ExceptionType}).", exception.GetType().Name);
                    return new(MoodleLinkResultKind.Success, [], false);
                }
            }
            finally { await context.CloseAsync(); }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Moodle link operation timed out during stage {Stage} ({ExceptionType}).", stage, exception.GetType().Name);
            return new(MoodleLinkResultKind.Unavailable, [], false);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase))
        {
            return new(MoodleLinkResultKind.NotConfigured, [], false);
        }
        catch (TimeoutException exception)
        {
            logger.LogWarning("Moodle login timed out during stage {Stage} ({ExceptionType}).", stage, exception.GetType().Name);
            return new(MoodleLinkResultKind.Unavailable, [], false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Moodle login or session operation failed during stage {Stage} ({ExceptionType}).", stage, exception.GetType().Name);
            return new(MoodleLinkResultKind.Unavailable, [], false);
        }
        finally { gate.Release(); }
    }

    public async Task<MoodleStatusResult> GetStatusAsync(long telegramUserId, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(false, false);
            return await WithStoredSessionAsync<MoodleStatusResult>(stored, async page =>
            {
                IResponse? response;
                try
                {
                    response = await page.GotoAsync(new Uri(options.Value.BaseUrl, "my/").ToString(),
                        new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
                }
                catch (TimeoutException exception)
                {
                    logger.LogWarning("Moodle session check timed out while opening the dashboard ({ExceptionType}); the saved session was retained.", exception.GetType().Name);
                    return new MoodleStatusResult(false, false, true);
                }

                if (page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                    return new MoodleStatusResult(false, true);
                if (!IsUniversityHost(page.Url) || response?.Status is >= 400)
                    return new MoodleStatusResult(false, false, true);
                return new MoodleStatusResult(true, false);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Moodle session check failed ({ExceptionType}); the saved session was retained.", exception.GetType().Name);
            return new(false, false, true);
        }
        finally { gate.Release(); }
    }

    public async Task<MoodleLinkResult> GetCoursesAsync(long telegramUserId, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            logger.LogInformation("Starting Moodle course retrieval; loading the authorized account's encrypted browser session.");
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(MoodleLinkResultKind.Expired, [], false);
            if (TryGetReadCache(stored, "courses", -1, out MoodleLinkResult? cached)) return cached!;
            logger.LogInformation("Encrypted Moodle session record was found.");
            var result = await WithStoredSessionAsync<MoodleLinkResult>(stored, async page =>
            {
                return await ReadCoursesOnPageAsync(page, cancellationToken);
            }, cancellationToken);
            if (result.Kind == MoodleLinkResultKind.Success && result.CoursesRetrieved)
                StoreReadCache(stored, "courses", -1, result, CourseListCacheLifetime);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Moodle course retrieval failed ({ExceptionType}). Safe message: {SafeMessage}. Stack trace: {StackTrace}",
                exception.GetType().FullName, SafeExceptionMessage(exception), exception.StackTrace);
            return new(MoodleLinkResultKind.Unavailable, [], false);
        }
        finally { gate.Release(); }
    }

    public async Task<MoodleAssignmentCourseListResult> GetAssignmentCoursesAsync(long telegramUserId, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            logger.LogInformation("Loading enrolled Moodle courses for assignment selection using the saved encrypted session.");
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(MoodleAssignmentsResultKind.Expired, []);
            if (TryGetReadCache(stored, "assignment-courses", -1, out MoodleAssignmentCourseListResult? cached)) return cached!;
            var result = await WithStoredSessionAsync(stored, async page => await ReadAssignmentCoursesOnPageAsync(page, cancellationToken), cancellationToken);
            if (result.Kind is MoodleAssignmentsResultKind.Success or MoodleAssignmentsResultKind.Partial)
                StoreReadCache(stored, "assignment-courses", -1, result,
                    result.Kind == MoodleAssignmentsResultKind.Success ? CourseListCacheLifetime : AssignmentCacheLifetime);
            return result;
        }
        catch (System.Security.Cryptography.CryptographicException exception)
        {
            logger.LogError("Saved Moodle session failed authenticated decryption ({ExceptionType}).", exception.GetType().Name);
            return new(MoodleAssignmentsResultKind.SessionRestoreFailed, []);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Moodle assignment course-list retrieval failed ({ExceptionType}). Safe message: {SafeMessage}. Stack trace: {StackTrace}",
                exception.GetType().FullName, SafeExceptionMessage(exception), exception.StackTrace);
            return new(MoodleAssignmentsResultKind.Unavailable, []);
        }
        finally { gate.Release(); }
    }

    public async Task<MoodleQuizResult> GetQuizzesAsync(long telegramUserId, int? selectedCourseId, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(MoodleQuizResultKind.Expired, [], 0, 0, 0, 0, 0, 0);
            var courseKey = selectedCourseId ?? -1;
            if (TryGetReadCache(stored, "quizzes", courseKey, out MoodleQuizResult? cached)) return cached!;
            var result = await WithStoredSessionAsync(stored, async page => await ReadQuizzesAsync(page, selectedCourseId, cancellationToken), cancellationToken);
            if (result.Kind is MoodleQuizResultKind.Success or MoodleQuizResultKind.Partial)
                StoreReadCache(stored, "quizzes", courseKey, result, QuizCacheLifetime);
            return result;
        }
        catch (System.Security.Cryptography.CryptographicException exception)
        {
            logger.LogError("Saved Moodle session failed authenticated decryption during quiz retrieval ({ExceptionType}).", exception.GetType().Name);
            return new(MoodleQuizResultKind.SessionRestoreFailed, [], 0, 0, 0, 0, 0, 0);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Moodle quiz retrieval failed ({ExceptionType}); safe message {SafeMessage}; stack trace {StackTrace}.",
                exception.GetType().FullName, SafeExceptionMessage(exception), exception.StackTrace);
            return new(MoodleQuizResultKind.Unavailable, [], 0, 0, 0, 0, 0, 0);
        }
        finally { gate.Release(); }
    }

    private async Task<MoodleQuizResult> ReadQuizzesAsync(IPage page, int? selectedCourseId, CancellationToken cancellationToken)
    {
        var courseResult = await ReadAssignmentCoursesOnPageAsync(page, cancellationToken);
        if (courseResult.Kind == MoodleAssignmentsResultKind.Expired) return new(MoodleQuizResultKind.Expired, [], 0, 0, 0, 0, 0, 0);
        if (courseResult.Kind is MoodleAssignmentsResultKind.Unavailable or MoodleAssignmentsResultKind.SessionRestoreFailed)
            return new(MoodleQuizResultKind.Unavailable, [], 0, 0, 0, 0, 0, 0);
        if (courseResult.Kind == MoodleAssignmentsResultKind.ExtractionFailed)
            return new(MoodleQuizResultKind.ExtractionFailed, [], 0, 0, 0, 0, 0, 0);
        var courses = selectedCourseId.HasValue ? courseResult.Courses.Where(c => c.Id == selectedCourseId.Value).ToArray() : courseResult.Courses.ToArray();
        if (selectedCourseId.HasValue && courses.Length == 0) return new(MoodleQuizResultKind.ExtractionFailed, [], 0, 0, 0, 0, 0, 0);
        var quizzes = new List<MoodleQuiz>();
        var inspected = 0; var empty = 0; var failedCourses = 0; var inspectedPages = 0; var failedPages = 0;
        foreach (var course in courses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var courseUrl = new Uri(options.Value.BaseUrl, $"course/view.php?id={course.Id}");
                var response = await page.GotoAsync(courseUrl.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
                if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                    return new(MoodleQuizResultKind.Expired, MoodleQuizExtractor.Deduplicate(quizzes), courses.Length, inspected, empty, failedCourses, inspectedPages, failedPages);
                if (response?.Status is >= 400) { failedCourses++; continue; }
                var links = await ReadVisibleQuizLinksAsync(page);
                var indexUrl = new Uri(options.Value.BaseUrl, $"mod/quiz/index.php?id={course.Id}");
                try
                {
                    var indexResponse = await page.GotoAsync(indexUrl.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15_000 });
                    if (IsUniversityHost(page.Url) && !page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase) && indexResponse?.Status < 400)
                        links = links.Concat(await ReadVisibleQuizLinksAsync(page, false)).ToArray();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                { logger.LogInformation("Moodle quiz index unavailable for course {CourseId} ({ExceptionType}); using course-page quiz links.", course.Id, exception.GetType().Name); }
                links = links.GroupBy(link => link.Href, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
                if (links.Length == 0)
                {
                    var body = await page.Locator("body").InnerTextAsync();
                    if (body.Contains("no quizzes", StringComparison.OrdinalIgnoreCase) || body.Contains("لا توجد اختبارات", StringComparison.OrdinalIgnoreCase) || body.Contains("لا توجد امتحانات", StringComparison.OrdinalIgnoreCase)) { inspected++; empty++; }
                    else failedCourses++;
                    continue;
                }
                inspected++;
                foreach (var link in links)
                {
                    try
                    {
                        var quiz = await ReadQuizDetailAsync(page, link, course.Name, cancellationToken);
                        if (quiz is null) failedPages++; else { quizzes.Add(quiz); inspectedPages++; }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    { failedPages++; logger.LogWarning("Moodle quiz detail failed for course {CourseId} ({ExceptionType}); safe message {SafeMessage}.", course.Id, exception.GetType().Name, SafeExceptionMessage(exception)); }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { failedCourses++; logger.LogWarning("Moodle quiz course scan failed for course {CourseId} ({ExceptionType}); safe message {SafeMessage}.", course.Id, exception.GetType().Name, SafeExceptionMessage(exception)); }
        }
        var distinct = MoodleQuizExtractor.Deduplicate(quizzes);
        var partial = courseResult.Kind == MoodleAssignmentsResultKind.Partial || failedCourses > 0 || failedPages > 0;
        logger.LogInformation("Moodle quiz retrieval complete: courses {CourseCount}, inspected {Inspected}, empty {Empty}, failed {Failed}; quiz details {Details}, failed {FailedDetails}, extracted {Extracted}.", courses.Length, inspected, empty, failedCourses, inspectedPages, failedPages, distinct.Count);
        return new(partial ? MoodleQuizResultKind.Partial : MoodleQuizResultKind.Success, distinct, courses.Length, inspected, empty, failedCourses, inspectedPages, failedPages);
    }

    private async Task<AssignmentLink[]> ReadVisibleQuizLinksAsync(IPage page, bool waitForVisible = true)
    {
        var links = page.Locator("a[href*='/mod/quiz/view.php?id=']").Visible;
        if (waitForVisible)
        {
            try { await links.First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 4_000 }); }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException) { }
        }
        return await links.EvaluateAllAsync<AssignmentLink[]>("els => els.map(a => ({ href: a.href.split('#')[0], title: (a.innerText || a.getAttribute('aria-label') || a.getAttribute('title') || '').trim() })).filter(x => x.href)");
    }

    private async Task<MoodleQuiz?> ReadQuizDetailAsync(IPage page, AssignmentLink link, string courseName, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(link.Href, UriKind.Absolute, out var uri) || !IsUniversityHost(uri.ToString())) return null;
        var response = await page.GotoAsync(uri.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
        if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase) || response?.Status is >= 400) return null;
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 3_000 }).ContinueOnTimeout();
        var json = await page.EvaluateAsync<string>("""
        () => {
          const text = e => (e?.innerText || e?.textContent || '').replace(/\s+/g, ' ').trim();
          const body = document.body?.innerText || '';
          const times = [...document.querySelectorAll('time[datetime], time[data-timestamp]')].map(e => ({label: text(e.parentElement?.parentElement || e.parentElement), value: e.getAttribute('datetime') || e.getAttribute('data-timestamp') || ''}));
          return JSON.stringify({title: text(document.querySelector('h1')) || text(document.querySelector('[data-region="activity-header"] h1')) || text(document.querySelector('.page-header-headings h1')),
            body, url: location.href, times});
        }
        """);
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<MoodleQuizPageSnapshot>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (snapshot is null) return null;
        if (string.IsNullOrWhiteSpace(snapshot.Title)) snapshot.Title = link.Title;
        snapshot.Url = SafeAssignmentUrl(page.Url);
        return MoodleQuizExtractor.Parse(snapshot, courseName, options.Value.TimeZoneId);
    }

    public Task<MoodleAssignmentsResult> GetAssignmentsAsync(long telegramUserId, CancellationToken cancellationToken) =>
        GetAssignmentsCoreAsync(telegramUserId, null, cancellationToken);

    public Task<MoodleAssignmentsResult> GetAssignmentsForCourseAsync(long telegramUserId, int courseId, CancellationToken cancellationToken) =>
        GetAssignmentsCoreAsync(telegramUserId, courseId, cancellationToken);

    public async Task<MoodleAssignmentSubmissionInfo> GetAssignmentSubmissionInfoAsync(long telegramUserId, MoodleAssignment assignment, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(MoodleAssignmentSubmissionKind.Expired, assignment.Title, false, false, [], null, 0);
            return await WithStoredSessionAsync<MoodleAssignmentSubmissionInfo>(stored, async page =>
            {
                if (!IsSafeAssignmentUrl(assignment.Url)) return new(MoodleAssignmentSubmissionKind.Unsupported, assignment.Title, false, false, [], null, 0, "رابط الواجب غير صالح.");
                var response = await page.GotoAsync(assignment.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
                if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                    return new(MoodleAssignmentSubmissionKind.Expired, assignment.Title, false, false, [], null, 0);
                if (response?.Status is >= 400) return new(MoodleAssignmentSubmissionKind.Unavailable, assignment.Title, false, false, [], null, 0);
                await OpenAssignmentSubmissionFormAsync(page);
                var json = await page.EvaluateAsync<string>("""
                () => {
                  const forms = [...document.querySelectorAll('form')];
                  const form = document.querySelector('#mform1') || forms.find(item => item.querySelector('[name="submitbutton"]')) || forms.find(item => item.querySelector('[data-fieldtype*="file"], [data-region*="filemanager"], .filemanager, .fp-btn-add')) || forms.find(item => item.querySelector('textarea[name*="onlinetext"], [contenteditable="true"]')) || forms[0];
                  if (!form) return JSON.stringify({text:false, files:false, extensions:[], maxBytes:0, maxFiles:0});
                  const textInputs = [...form.querySelectorAll('textarea, [contenteditable="true"], iframe')];
                  const text = textInputs.some(e => /onlinetext|editor|text/i.test((e.name || '') + ' ' + (e.id || '') + ' ' + (e.className || '')));
                  const fileInput = form.querySelector('input[type="file"]');
                  const fileRegion = form.querySelector('[data-fieldtype*="filemanager"], [data-fieldtype="filepicker"], [data-region*="filemanager"], [id*="filemanager"], .filemanager, .filemanager-container, .fm-content, .fp-btn-add');
                  const files = !!fileInput || !!fileRegion;
                  const accept = fileInput?.getAttribute('accept') || form.querySelector('[data-filetypes]')?.getAttribute('data-filetypes') || fileRegion?.getAttribute('data-filetypes') || '';
                  const extensions = [...new Set(accept.match(/\.[a-z0-9]+/gi) || [])].map(x => x.toLowerCase());
                  const labels = (form.innerText || '').normalize('NFKC')
                    .replace(/[\u061c\u064b-\u065f\u0670\u200e\u200f]/g, '')
                    .replace(/[٠-٩۰-۹]/g, digit => String(digit.charCodeAt(0) & 15));
                  const maxText = labels.match(/(?:maximum file size|max file size|أقصى حجم للملف)[^\d]{0,40}(\d+(?:[.,]\d+)?)\s*(bytes?|b|kib?|kb|mib?|mb|gib?|gb|ميغا\s?بايت|ميجابايت|كيلوبايت|بايت)/i);
                  let labelledBytes = 0;
                  if (maxText) {
                    const amount = Number(maxText[1].replace(',', '.'));
                    const unit = maxText[2].toLowerCase();
                    const multiplier = /^(g|gi|gib|gb)|جيجا/.test(unit) ? 1024 ** 3 : /^(m|mi|mib|mb)|ميغا|ميجا/.test(unit) ? 1024 ** 2 : /^(k|ki|kib|kb)|كيلو/.test(unit) ? 1024 : 1;
                    labelledBytes = Math.floor(amount * multiplier);
                  }
                  // Prefer the human-visible filemanager limits. A filepicker's temporary
                  // input can advertise a lower per-selection limit than the assignment itself.
                  const maxBytes = Number(labelledBytes || fileRegion?.getAttribute('data-maxbytes') || form.querySelector('[data-maxbytes]')?.getAttribute('data-maxbytes') || fileInput?.getAttribute('data-maxbytes') || 0);
                  const visibleMaxFiles = labels.match(/(?:maximum number of files|max(?:imum)? files|أقصى عدد(?: للملفات)?|الحد الأقصى لعدد الملفات)[^\d]{0,30}(\d+)/i);
                  const maxFiles = Number(visibleMaxFiles?.[1] || fileRegion?.getAttribute('data-maxfiles') || form.querySelector('[data-maxfiles]')?.getAttribute('data-maxfiles') || fileInput?.getAttribute('data-maxfiles') || 0);
                  return JSON.stringify({text, files, extensions, maxBytes, maxFiles});
                }
                """);
                var form = System.Text.Json.JsonSerializer.Deserialize<SubmissionFormSnapshot>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                if (form is null || (!form.Text && !form.Files))
                    return new(MoodleAssignmentSubmissionKind.Unsupported, assignment.Title, false, false, [], null, 0, "لم أتعرف على طريقة التسليم المفعّلة في نموذج Moodle؛ لم أرسل أي شيء.");
                return new(MoodleAssignmentSubmissionKind.Ready, assignment.Title, form.Text, form.Files,
                    form.Extensions ?? [], form.MaxBytes > 0 ? form.MaxBytes : null, form.MaxFiles > 0 ? form.MaxFiles : 1);
            }, cancellationToken);
        }
        catch (System.Security.Cryptography.CryptographicException)
        { return new(MoodleAssignmentSubmissionKind.Unavailable, assignment.Title, false, false, [], null, 0, "تعذر فك تشفير جلسة Moodle."); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Could not inspect Moodle assignment submission form ({ExceptionType}).", exception.GetType().Name);
            return new(MoodleAssignmentSubmissionKind.Unavailable, assignment.Title, false, false, [], null, 0);
        }
        finally { gate.Release(); }
    }

    public async Task<MoodleAssignmentSubmissionResult> SubmitAssignmentAsync(long telegramUserId, MoodleAssignment assignment,
        MoodleAssignmentSubmissionMethod method, string? text, string? fileName, string? mimeType, byte[]? fileBytes, CancellationToken cancellationToken)
    {
        var files = fileBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(fileName)
            ? new[] { new MoodleAssignmentFile(fileName, mimeType, fileBytes) }
            : [];
        return await SubmitAssignmentAsync(telegramUserId, assignment, method, text, files, cancellationToken);
    }

    public async Task<MoodleAssignmentSubmissionResult> SubmitAssignmentAsync(long telegramUserId, MoodleAssignment assignment,
        MoodleAssignmentSubmissionMethod method, string? text, IReadOnlyList<MoodleAssignmentFile> files, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(false, "انتهت جلسة Moodle أو لم تعد موجودة. أرسل /link لإعادة الربط.");
            InvalidateReadCache(telegramUserId);
            return await WithStoredSessionAsync<MoodleAssignmentSubmissionResult>(stored, async page =>
            {
                if (!IsSafeAssignmentUrl(assignment.Url)) return new(false, "رابط الواجب غير صالح.");
                async Task<string?> OpenEditorAsync()
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = await page.GotoAsync(assignment.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
                    if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                        return "انتهت جلسة Moodle؛ أرسل /link لإعادة الربط.";
                    if (response?.Status is >= 400) return "تعذر فتح صفحة الواجب في Moodle.";
                    await OpenAssignmentSubmissionFormAsync(page);
                    return null;
                }

                var openError = await OpenEditorAsync();
                if (openError is not null) return new(false, openError);
                using var uploadFiles = method == MoodleAssignmentSubmissionMethod.File ? new AssignmentUploadFiles() : null;
                if (method == MoodleAssignmentSubmissionMethod.OnlineText)
                {
                    if (string.IsNullOrWhiteSpace(text)) return new(false, "النص فارغ.");
                    var editor = page.Locator("textarea[name*='onlinetext']:visible, textarea[id*='onlinetext']:visible, textarea[id*='editor']:visible").First;
                    if (await editor.CountAsync() > 0) await editor.FillAsync(text);
                    else
                    {
                        var editable = page.Locator("[contenteditable='true'][id*='editor']:visible, .editor_atto_content[contenteditable='true']:visible").First;
                        if (await editable.CountAsync() > 0) await editable.FillAsync(text);
                        else
                        {
                            var tinyBody = page.FrameLocator(".tox-edit-area iframe").Locator("body");
                            if (await tinyBody.CountAsync() == 0) return new(false, "نموذج النص غير متاح في صفحة Moodle؛ لم يتم الحفظ.");
                            await tinyBody.FillAsync(text);
                        }
                    }
                }
                else
                {
                    if (files.Count == 0 || files.Any(file => file.Contents.Length == 0 || string.IsNullOrWhiteSpace(file.FileName)))
                        return new(false, "لم يتم استلام ملفات صالحة.");
                    var paths = await uploadFiles!.WriteAsync(files, cancellationToken);
                    var error = await UploadAssignmentFilesAsync(page, paths, cancellationToken);
                    if (error == DraftUploadTimeout)
                    {
                        // The first attempt never reached Save changes. Start with a fresh editor.
                        logger.LogWarning("Moodle assignment draft did not show all {FileCount} files in time. Reopening the editor for one upload retry.", paths.Count);
                        error = await OpenEditorAsync() ?? await UploadAssignmentFilesAsync(page, paths, cancellationToken);
                    }
                    if (error is not null) return new(false, error);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var save = page.Locator("form:visible").Locator(SubmissionSaveButton).First;
                if (await save.CountAsync() == 0) return new(false, "زر حفظ نموذج التسليم غير موجود؛ لم يتم إرسال الواجب.");
                await save.ClickAsync();
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10_000 }).ContinueOnTimeout();
                var finalSubmit = page.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("submit assignment|تقديم الواجب|إرسال الواجب", System.Text.RegularExpressions.RegexOptions.IgnoreCase) }).First;
                if (await finalSubmit.CountAsync() > 0)
                {
                    await finalSubmit.ClickAsync();
                    var confirm = page.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex("submit assignment|confirm|تقديم الواجب|تأكيد", System.Text.RegularExpressions.RegexOptions.IgnoreCase) }).Last;
                    if (await confirm.CountAsync() > 0) await confirm.ClickAsync();
                    await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10_000 }).ContinueOnTimeout();
                }
                var verified = await ReadAssignmentDetailAsync(page,
                    new AssignmentLink { Href = assignment.Url, Title = assignment.Title }, assignment.Course, cancellationToken);
                var confirmed = verified?.Status is MoodleAssignmentStatus.Submitted or MoodleAssignmentStatus.SubmittedLate
                    or MoodleAssignmentStatus.Graded or MoodleAssignmentStatus.NeedsRevision;
                return confirmed ? new(true, "أكد Moodle استلام الواجب.") : new(false, "حفظت Moodle التغييرات، لكن لم أتمكن من التحقق من اكتمال التسليم النهائي. افتح صفحة الواجب للتأكد من حالته.");
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Moodle assignment submission failed ({ExceptionType}).", exception.GetType().Name);
            return new(false, "تعذر إكمال التسليم في Moodle. افتح الواجب وتأكد من حالته قبل إعادة المحاولة حتى لا يتكرر الإرسال.");
        }
        finally { gate.Release(); }
    }

    public async Task<(string[] Files, string? Message, bool Deleted)> ManageSubmissionFilesAsync(long userId, MoodleAssignment assignment,
        string? file, bool delete, Func<Stream, string, CancellationToken, Task>? send, CancellationToken cancellationToken, bool removeSubmission = false)
    {
        var gate = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!IsSafeAssignmentUrl(assignment.Url)) return ([], "رابط الواجب غير صالح.", false);
            var stored = await sessions.GetAsync(userId, cancellationToken);
            if (stored is null) return ([], "اربط حساب Moodle باستخدام /link أولاً.", false);
            return await WithStoredSessionAsync<(string[], string?, bool)>(stored, async page =>
            {
                var response = await page.GotoAsync(assignment.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
                if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                    return ([], "انتهت جلسة Moodle. أرسل /link لإعادة الربط.", false);
                if (response?.Ok != true) return ([], "تعذر فتح صفحة الواجب في Moodle.", false);
                await OpenAssignmentSubmissionFormAsync(page);
                if (!IsSafeAssignmentUrl(page.Url) ||
                    System.Web.HttpUtility.ParseQueryString(new Uri(page.Url).Query).Get("action") != "editsubmission")
                    return ([], "Moodle لا يتيح تحرير هذا التسليم حالياً.", false);

                var manager = page.Locator("form .filemanager:visible").First;
                if (await manager.CountAsync() == 0)
                    return ([], "Moodle لا يتيح تحرير ملفات هذا التسليم حالياً.", false);
                await manager.Locator(".fp-content:visible, .fm-empty-container:visible").First
                    .WaitForAsync(new() { Timeout = 15_000 }).ContinueOnTimeout();
                await manager.Locator(".filemanager-loading:visible").WaitForAsync(new()
                    { State = WaitForSelectorState.Hidden, Timeout = 15_000 });
                var labels = manager.Locator(".fp-filename:visible");
                if (file is null)
                    return ((await labels.AllTextContentsAsync()).Select(name => name.Trim())
                        .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray(), null, false);

                var match = labels.Filter(new() { HasTextRegex = new(@"^\s*" + System.Text.RegularExpressions.Regex.Escape(file) + @"\s*$") });
                if (await match.CountAsync() != 1)
                    return ([], "الملف لم يعد موجوداً أو اسمه مكرر. افتح القائمة من جديد.", false);
                if (delete && removeSubmission)
                {
                    var form = manager.Locator("xpath=ancestor::form[1]");
                    if (await labels.CountAsync() != 1 || await manager.Locator(".fp-folder").CountAsync() > 0
                        || await form.Locator("[name^='assignsubmission_onlinetext'], [name^='onlinetext']").CountAsync() > 0)
                        return ([], "تغيّر محتوى التسليم. افتح قائمة الملفات من جديد.", false);

                    await page.GotoAsync(assignment.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
                    var remove = SubmissionActionButton(page, "removesubmissionconfirm");
                    if (await remove.CountAsync() != 1)
                        return ([], "Moodle لا يتيح إزالة هذا التسليم حالياً.", false);
                    await remove.ClickAsync();
                    var confirmRemoval = SubmissionActionButton(page, "removesubmission");
                    if (!IsSafeAssignmentUrl(page.Url) || await confirmRemoval.CountAsync() != 1)
                        return ([], "تعذر فتح تأكيد إزالة التسليم في Moodle.", false);
                    cancellationToken.ThrowIfCancellationRequested();
                    await confirmRemoval.ClickAsync();
                    InvalidateReadCache(userId);
                    var verified = await ReadAssignmentDetailAsync(page,
                        new AssignmentLink { Href = assignment.Url, Title = assignment.Title }, assignment.Course, cancellationToken);
                    logger.LogInformation("Moodle whole submission removal verification status: {Status}.", verified?.Status);
                    return verified?.Status == MoodleAssignmentStatus.NotSubmitted
                        ? ([], "تمت إزالة التسليم والملف من Moodle.", true)
                        : ([], "تعذر التحقق من إزالة التسليم. راجع حالة الواجب في Moodle.", false);
                }
                await match.ClickAsync();
                if (!delete)
                {
                    var download = await page.RunAndWaitForDownloadAsync(
                        () => SubmissionFileAction(page, ".fp-file-download", "Download|التنزيل|تنزيل").ClickAsync(),
                        new() { Timeout = 60_000 });
                    try
                    {
                        var path = await download.PathAsync();
                        await using var stream = File.OpenRead(path!);
                        if (stream.Length > 50_000_000) return ([], "حجم الملف أكبر من حد الإرسال عبر Telegram.", false);
                        await send!(stream, file, cancellationToken);
                        return ([], null, false);
                    }
                    finally { await download.DeleteAsync(); }
                }

                await SubmissionFileAction(page, ".fp-file-delete", "Delete|حذف").ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { NameRegex = new("^(Yes|نعم)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) }).ClickAsync();
                await match.WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 20_000 });
                var save = manager.Locator("xpath=ancestor::form[1]").Locator(SubmissionSaveButton).First;
                await save.ClickAsync();
                InvalidateReadCache(userId);
                var status = page.Locator(".submissionstatustable, [data-region='submission-status']").First;
                await status.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15_000 }).ContinueOnTimeout();
                var links = await status.Locator("a").AllTextContentsAsync();
                if (await status.IsVisibleAsync() && !await save.IsVisibleAsync() && !links.Any(name => name.Trim() == file))
                    return ([], $"تم حذف «{file}» وحفظ التغييرات في Moodle.", true);
                logger.LogWarning("Moodle did not verify file deletion after saving the edited submission. Editor visible: {EditorVisible}.", await save.IsVisibleAsync());
                return ([], "تعذر التحقق من حفظ الحذف. افحص حالة التسليم في Moodle.", false);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Moodle submission file operation failed ({ExceptionType}).", exception.GetType().Name);
            return ([], "تعذر إكمال العملية. راجع حالة التسليم في Moodle قبل إعادة المحاولة.", false);
        }
        finally { gate.Release(); }
    }

    private static ILocator SubmissionActionButton(IPage page, string action) => page.Locator(
        $"a[href*='/mod/assign/view.php'][href$='action={action}']:visible, " +
        $"a[href*='/mod/assign/view.php'][href*='action={action}&']:visible, " +
        $"form:has(input[name='action'][value='{action}']) button[type='submit']:visible, " +
        $"form:has(input[name='action'][value='{action}']) input[type='submit']:visible");

    internal static ILocator SubmissionFileAction(IPage page, string controlClass, string labels)
    {
        var dialog = page.Locator("[role='dialog']:visible, .moodle-dialogue:visible");
        return page.Locator(controlClass + ":visible")
            .Or(dialog.GetByRole(AriaRole.Button, new()
            {
                NameRegex = new($"^({labels})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            }));
    }

    private static bool IsSafeAssignmentUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath.Equals("/mod/assign/view.php", StringComparison.OrdinalIgnoreCase)
        && IsUniversityHost(uri.ToString()) && !string.IsNullOrWhiteSpace(System.Web.HttpUtility.ParseQueryString(uri.Query).Get("id"));

    private static async Task OpenAssignmentSubmissionFormAsync(IPage page)
    {
        var editorUrl = new UriBuilder(page.Url);
        var query = System.Web.HttpUtility.ParseQueryString(editorUrl.Query);
        if (!string.Equals(query.Get("action"), "editsubmission", StringComparison.OrdinalIgnoreCase))
        {
            var actionLink = page.Locator("a[href*='action=editsubmission'], button[data-action*='editsubmission']")
                .Or(page.GetByRole(AriaRole.Button, new()
                {
                    NameRegex = new("^(Add submission|Edit submission|إضافة تسليم|تحرير التسليم)$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                })).First;
            if (await actionLink.CountAsync() == 0)
            {
                actionLink = page.GetByRole(AriaRole.Link, new() { NameRegex = new System.Text.RegularExpressions.Regex("add submission|edit submission|إضافة تسليم|تحرير التسليم", System.Text.RegularExpressions.RegexOptions.IgnoreCase) }).First;
            }
            if (await actionLink.CountAsync() == 0) return;
            await actionLink.ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 15_000 }).ContinueOnTimeout();
        }
    }

    private const string SubmissionSaveButton =
        "button[name='submitbutton'], input[name='submitbutton'], button:has-text('Save changes'), button:has-text('حفظ التغييرات')";
    private const string DraftUploadTimeout = "لم تظهر جميع الملفات في مسودة Moodle قبل انتهاء مهلة الرفع؛ لم يُحفظ التسليم.";

    internal sealed class AssignmentUploadFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("wawshni-assignment-");
        private readonly List<string> paths = [];

        internal async Task<IReadOnlyList<string>> WriteAsync(IReadOnlyList<MoodleAssignmentFile> files, CancellationToken cancellationToken)
        {
            foreach (var file in files)
            {
                var name = Path.GetFileName(file.FileName);
                if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
                    throw new InvalidDataException("Invalid Moodle attachment filename.");
                var path = Path.Combine(directory.FullName, name);
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                paths.Add(path);
                await stream.WriteAsync(file.Contents.AsMemory(), cancellationToken);
            }
            return paths;
        }

        public void Dispose()
        {
            foreach (var path in paths) File.Delete(path);
            directory.Delete();
        }
    }

    internal static async Task<string?> UploadAssignmentFilesAsync(IPage page, IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var form = page.Locator("form:visible").Filter(new() { Has = page.Locator(SubmissionSaveButton) })
            .Filter(new() { Has = page.Locator(".filemanager, .filemanager-container, input[type='file']") }).First;
        var manager = form.Locator(".filemanager:visible, .filemanager-container:visible").First;
        if (await manager.CountAsync() == 0)
        {
            var input = form.Locator("input[type='file']").First;
            if (await input.CountAsync() == 0) return "لم يظهر حقل رفع الملفات في نموذج Moodle.";
            if (paths.Count > 1 && await input.GetAttributeAsync("multiple") is null)
                return "حقل الرفع المباشر في Moodle يسمح بملف واحد.";
            await input.SetInputFilesAsync(paths);
            return null;
        }

        var names = paths.Select(path => Path.GetFileName(path)).ToArray();
        foreach (var name in names)
        {
            if (await HasDraftFileAsync(manager, name))
                return $"يوجد ملف باسم «{name}» في مسودة Moodle. راجع المسودة أو غيّر الاسم قبل التسليم.";
        }

        var innerContainer = manager.Locator(".filemanager-container:visible").First;
        var dropTarget = await innerContainer.CountAsync() > 0 ? innerContainer : manager;
        if (await page.Locator("body.dndsupported").CountAsync() > 0
            && await manager.Locator(".dndupload-target").CountAsync() > 0)
        {
            // Load local paths so the browser can stream file data without serializing bytes through Playwright.
            await DropAssignmentFilesAsync(page, dropTarget, paths);
            return await WaitForDraftFilesAsync(page, manager, names, cancellationToken);
        }

        var addFile = manager.Locator(".fp-btn-add:visible, [data-action='add-file']:visible, [data-action='addfile']:visible").First;
        var picker = page.Locator(".file-picker:visible, .moodle-dialogue:visible:has(.fp-repo)").First;
        var uploadInput = picker.Locator("input[type='file']:visible").First;
        var repository = picker.Locator(".fp-repo:visible:has(img[src*='repository_upload']), .fp-repo:visible:has(img[src*='/repository/upload/']), .fp-repo-upload:visible, [data-repository='upload']:visible")
            .Or(picker.Locator(".fp-repo:visible").Filter(new()
            {
                HasTextRegex = new(@"upload\s+(?:a\s+)?file|(?:[اإأ]?رفع|تحميل|إيداع)\s+ملف", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            })).First;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await addFile.ClickAsync();
            await uploadInput.Or(repository).First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 20_000 })
                .ContinueOnTimeout();
            if (!await uploadInput.IsVisibleAsync())
            {
                if (!await repository.IsVisibleAsync()) return "تعذر فتح مستودع رفع الملفات في Moodle؛ لم يُحفظ التسليم.";
                await repository.ClickAsync();
            }
            await uploadInput.SetInputFilesAsync(path, new() { Timeout = 20_000 });
            await picker.Locator(".fp-upload-btn:visible").First.ClickAsync();
            var select = page.Locator(".moodle-dialogue:visible .fp-select-confirm:visible").First;
            var error = await WaitForDraftFilesAsync(page, manager, [Path.GetFileName(path)], cancellationToken, select);
            if (error is not null) return error;
        }
        return null;
    }

    private static async Task DropAssignmentFilesAsync(IPage page, ILocator target, IReadOnlyList<string> paths)
    {
        const string inputId = "wawshni-assignment-drop-input";
        await page.EvaluateAsync("""
            id => {
              const input = document.createElement('input');
              input.type = 'file';
              input.multiple = true;
              input.hidden = true;
              input.id = id;
              document.body.append(input);
            }
            """, inputId);
        try
        {
            await page.Locator("#" + inputId).SetInputFilesAsync(paths);
            await target.EvaluateAsync("""
                (target, id) => {
                  const dataTransfer = new DataTransfer();
                  for (const file of document.getElementById(id).files) dataTransfer.items.add(file);
                  for (const type of ['dragenter', 'dragover', 'drop']) {
                    target.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer }));
                  }
                }
                """, inputId);
        }
        finally
        {
            if (!page.IsClosed) await page.EvaluateAsync("id => document.getElementById(id)?.remove()", inputId);
        }
    }

    private static Task<bool> HasDraftFileAsync(ILocator manager, string fileName) =>
        manager.EvaluateAsync<bool>("""
            (manager, fileName) => {
              const entries = manager.querySelectorAll('.fp-filename, .fp-file [title], .fp-file [aria-label], [data-filename]');
              return [...entries].some(entry => entry.getClientRects().length > 0 &&
                [entry.textContent, entry.getAttribute('title'), entry.getAttribute('aria-label'), entry.getAttribute('data-filename')]
                  .some(value => value?.trim().normalize('NFC') === fileName.normalize('NFC')));
            }
            """, fileName);

    private static async Task<string?> WaitForDraftFilesAsync(IPage page, ILocator manager, string[] names,
        CancellationToken cancellationToken, ILocator? select = null)
    {
        var alerts = page.Locator(".moodle-dialogue:visible, [role='alert']:visible")
            .Filter(new() { HasTextRegex = new(@"error connecting to the server|خطأ في الاتصال بالخادم|تعذر الاتصال بالخادم", System.Text.RegularExpressions.RegexOptions.IgnoreCase) })
            .Or(page.Locator(".file-picker:visible .fp-error:visible, .moodle-dialogue:visible .fp-msg:visible")).First;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(90))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await alerts.IsVisibleAsync())
                return "أبلغ Moodle عن خطأ أثناء رفع الملفات؛ لم يُحفظ التسليم.";
            if (select is not null && await select.IsVisibleAsync())
            {
                await select.ClickAsync();
                select = null;
            }

            var allPresent = true;
            foreach (var name in names)
                allPresent &= await HasDraftFileAsync(manager, name);
            if (allPresent && await manager.Locator(".dndupload-inprogress").CountAsync() == 0)
                return null;
            await Task.Delay(250, cancellationToken);
        }
        return DraftUploadTimeout;
    }

    private sealed class SubmissionFormSnapshot
    {
        public bool Text { get; set; }
        public bool Files { get; set; }
        public string[]? Extensions { get; set; }
        public long MaxBytes { get; set; }
        public int MaxFiles { get; set; }
    }

    private async Task<MoodleAssignmentsResult> GetAssignmentsCoreAsync(long telegramUserId, int? selectedCourseId, CancellationToken cancellationToken)
    {
        var gate = _userLocks.GetOrAdd(telegramUserId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            logger.LogInformation("Starting Moodle assignment retrieval using the saved encrypted session; selected course filter {SelectedCourseId}.", selectedCourseId);
            var stored = await sessions.GetAsync(telegramUserId, cancellationToken);
            if (stored is null) return new(MoodleAssignmentsResultKind.Expired, []);
            var courseKey = selectedCourseId ?? -1;
            if (TryGetReadCache(stored, "assignments", courseKey, out MoodleAssignmentsResult? cached)) return cached!;
            var result = await WithStoredSessionAsync(stored, async page => await ReadAssignmentsOnPageAsync(page, cancellationToken, selectedCourseId), cancellationToken);
            if (result.Kind is MoodleAssignmentsResultKind.Success or MoodleAssignmentsResultKind.Partial)
                StoreReadCache(stored, "assignments", courseKey, result, AssignmentCacheLifetime);
            return result;
        }
        catch (System.Security.Cryptography.CryptographicException exception)
        {
            logger.LogError("Saved Moodle session failed authenticated decryption ({ExceptionType}).", exception.GetType().Name);
            return new(MoodleAssignmentsResultKind.SessionRestoreFailed, []);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Moodle assignment retrieval failed ({ExceptionType}). Safe message: {SafeMessage}. Stack trace: {StackTrace}",
                exception.GetType().FullName, SafeExceptionMessage(exception), exception.StackTrace);
            return new(MoodleAssignmentsResultKind.Unavailable, []);
        }
        finally { gate.Release(); }
    }

    private async Task<MoodleAssignmentCourseListResult> ReadAssignmentCoursesOnPageAsync(IPage page, CancellationToken cancellationToken)
    {
        var target = MoodleCoursePageUrl.FromBaseUrl(options.Value.BaseUrl);
        var response = await page.GotoAsync(target.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
        logger.LogInformation("Moodle assignment course picker loaded; final URL {FinalUrl}; HTTP status {StatusCode}.", SafeUrl(page.Url), response?.Status.ToString() ?? "unavailable");
        if (!IsUniversityHost(page.Url) || response?.Status is >= 400) return new(MoodleAssignmentsResultKind.Unavailable, []);
        if (page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)) return new(MoodleAssignmentsResultKind.Expired, []);

        var foundLinks = new List<CourseLink>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new Uri(page.Url);
        var incomplete = false;
        string? incompleteReason = null;
        for (var pageNumber = 0; pageNumber < 50; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(current.AbsoluteUri))
            {
                incomplete = true;
                incompleteReason = "pagination repeated a previously visited URL";
                break;
            }
            var anchors = page.Locator("a[href*='course/view.php']").Visible;
            if (pageNumber == 0)
            {
                try { await anchors.First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 12_000 }); }
                catch (TimeoutException)
                {
                    logger.LogWarning("Moodle assignment course picker showed no visible course link within 12 seconds; final URL {FinalUrl}; page title {PageTitle}. Inspecting the DOM before deciding the result.",
                        SafeUrl(page.Url), await page.TitleAsync());
                }
                catch (PlaywrightException) { /* Inspect a possible explicit empty-course state below. */ }
            }
            var pageLinks = await anchors.EvaluateAllAsync<CourseLink[]>("els => els.map(a => ({ href: a.href, name: (a.innerText || a.getAttribute('aria-label') || a.getAttribute('title') || '').trim() })).filter(x => x.href)");
            foundLinks.AddRange(pageLinks);
            var nextLink = page.Locator(".pagination a[rel='next'], nav[aria-label*='pagination' i] a[aria-label*='next' i], nav[aria-label*='التصفح'] a[aria-label*='التالي'], a[aria-label='Next page'], a[aria-label='الصفحة التالية']");
            if (await nextLink.CountAsync() == 0) break;
            if (pageNumber == 49)
            {
                incomplete = true;
                incompleteReason = "pagination limit reached";
                break;
            }
            var href = await nextLink.First.GetAttributeAsync("href");
            if (!Uri.TryCreate(current, href, out var nextUri) || !IsUniversityHost(nextUri.ToString()))
            {
                incomplete = true;
                incompleteReason = "next-page link was invalid or outside the Moodle host";
                break;
            }
            current = nextUri;
            var pageResponse = await page.GotoAsync(current.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
            if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)) return new(MoodleAssignmentsResultKind.Expired, []);
            if (pageResponse?.Status is >= 400)
            {
                incomplete = true;
                incompleteReason = $"next page returned HTTP {pageResponse.Status}";
                break;
            }
        }

        var links = MoodleCourseDomExtractor.NormalizeLinks(foundLinks.Select(link => new MoodleCourseLink(link.Name, link.Href)), options.Value.BaseUrl);
        var courses = MoodleCourseDomExtractor.ToAssignmentOptions(links);
        logger.LogInformation("Moodle assignment picker found {CourseCount} enrolled courses; course list incomplete {Incomplete}; reason {IncompleteReason}.",
            courses.Count, incomplete, incompleteReason ?? "none");
        if (courses.Count == 0)
            return await HasExplicitEmptyCourseMessageAsync(page)
                ? new(MoodleAssignmentsResultKind.Success, [])
                : new(MoodleAssignmentsResultKind.ExtractionFailed, []);
        return new(incomplete ? MoodleAssignmentsResultKind.Partial : MoodleAssignmentsResultKind.Success, courses);
    }

    private async Task<MoodleAssignmentsResult> ReadAssignmentsOnPageAsync(IPage page, CancellationToken cancellationToken, int? selectedCourseId = null)
    {
        var target = MoodleCoursePageUrl.FromBaseUrl(options.Value.BaseUrl);
        var response = await page.GotoAsync(target.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
        logger.LogInformation("Moodle assignments stage {Stage}: final URL {FinalUrl}; page title {PageTitle}; HTTP status {StatusCode}.",
            "course-list-navigation", SafeUrl(page.Url), await page.TitleAsync(), response?.Status.ToString() ?? "unavailable");
        if (!IsUniversityHost(page.Url)) return new(MoodleAssignmentsResultKind.Unavailable, []);
        if (page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)) return new(MoodleAssignmentsResultKind.Expired, []);
        if (response?.Status is >= 400) return new(MoodleAssignmentsResultKind.Unavailable, []);

        var courses = new List<CourseLink>();
        var coursePages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coursePageUrl = new Uri(page.Url);
        var coursePaginationTruncated = false;
        var coursePaginationFailed = false;
        for (var pageNumber = 0; pageNumber < 50; pageNumber++)
        {
            if (!coursePages.Add(coursePageUrl.AbsoluteUri))
            {
                coursePaginationFailed = true;
                logger.LogWarning("Moodle course list pagination repeated a page URL; retaining courses already discovered.");
                break;
            }
            var courseAnchors = page.Locator("a[href*='course/view.php']").Visible;
            if (pageNumber == 0)
            {
                try { await courseAnchors.First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 12_000 }); }
                catch (TimeoutException)
                {
                    logger.LogWarning("Moodle course list showed no visible course link within 12 seconds; final URL {FinalUrl}; page title {PageTitle}. Inspecting the DOM before deciding the result.",
                        SafeUrl(page.Url), await page.TitleAsync());
                }
                catch (PlaywrightException) { /* Log the observed counts below; absence alone does not mean no enrollment. */ }
            }
            var pageCourses = await courseAnchors.EvaluateAllAsync<CourseLink[]>("els => els.map(a => ({ href: a.href, name: (a.innerText || a.getAttribute('aria-label') || a.getAttribute('title') || '').trim() })).filter(x => x.href)");
            courses.AddRange(pageCourses);
            if (pageNumber == 0)
                logger.LogInformation("Moodle assignments stage {Stage}: visible course links {VisibleCourseLinkCount}; page {PageNumber}.", "course-link-discovery", pageCourses.Length, pageNumber + 1);
            if (selectedCourseId.HasValue && pageCourses.Any(course =>
                    Uri.TryCreate(course.Href, UriKind.Absolute, out var courseUri)
                    && int.TryParse(System.Web.HttpUtility.ParseQueryString(courseUri.Query)["id"], out var discoveredId)
                    && discoveredId == selectedCourseId.Value))
            {
                logger.LogInformation("Selected Moodle course was found on course-list page {PageNumber}; stopping pagination after validating enrollment.", pageNumber + 1);
                break;
            }
            var nextLink = page.Locator(".pagination a[rel='next'], nav[aria-label*='pagination' i] a[aria-label*='next' i], nav[aria-label*='التصفح'] a[aria-label*='التالي'], a[aria-label='Next page'], a[aria-label='الصفحة التالية']");
            if (await nextLink.CountAsync() == 0) break;
            if (pageNumber == 49) { coursePaginationTruncated = true; break; }
            var nextHref = await nextLink.First.GetAttributeAsync("href");
            if (!Uri.TryCreate(coursePageUrl, nextHref, out var nextUri) || !IsUniversityHost(nextUri.ToString()))
            {
                coursePaginationFailed = true;
                logger.LogWarning("Moodle course list pagination link was invalid; retaining courses already discovered.");
                break;
            }
            coursePageUrl = nextUri;
            IResponse? coursePageResponse;
            try { coursePageResponse = await page.GotoAsync(coursePageUrl.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 }); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                coursePaginationFailed = true;
                logger.LogWarning("Moodle course list pagination failed ({ExceptionType}); retaining courses already discovered.", exception.GetType().Name);
                break;
            }
            if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)) return new(MoodleAssignmentsResultKind.Expired, []);
            if (coursePageResponse?.Status is >= 400)
            {
                coursePaginationFailed = true;
                logger.LogWarning("Moodle course list pagination returned HTTP {StatusCode}; retaining courses already discovered.", coursePageResponse.Status);
                break;
            }
        }
        var allDiscoveredCourses = MoodleCourseDomExtractor.NormalizeLinks(
            courses.Select(c => new MoodleCourseLink(c.Name, c.Href)), options.Value.BaseUrl);
        logger.LogInformation("Moodle assignments stage {Stage}: unique enrolled courses {CourseCount} from {CourseLinkCount} links.",
            "course-link-normalization", allDiscoveredCourses.Count, courses.Count);
        var distinctCourses = selectedCourseId.HasValue
            ? allDiscoveredCourses.Where(course => int.TryParse(System.Web.HttpUtility.ParseQueryString(new Uri(course.Href).Query)["id"], out var id) && id == selectedCourseId.Value).ToList()
            : allDiscoveredCourses.ToList();
        if (selectedCourseId.HasValue && distinctCourses.Count == 0)
        {
            logger.LogWarning("Selected Moodle course {CourseId} is not in the current user's enrolled course list.", selectedCourseId.Value);
            return new(MoodleAssignmentsResultKind.ExtractionFailed, []);
        }
        if (distinctCourses.Count == 0)
        {
            logger.LogWarning("Moodle assignments stage {Stage}: no course URLs passed validation; final URL {FinalUrl}; page title {PageTitle}.",
                "course-link-normalization", SafeUrl(page.Url), await page.TitleAsync());
            if (await HasExplicitEmptyCourseMessageAsync(page))
                return new(MoodleAssignmentsResultKind.Success, []);
            return new(MoodleAssignmentsResultKind.ExtractionFailed, []);
        }

        var collected = new List<MoodleAssignment>();
        var failures = coursePaginationTruncated || coursePaginationFailed ? 1 : 0;
        var recognizedCoursePages = 0;
        var coursesInspected = 0;
        var coursesWithoutAssignments = 0;
        var coursesFailed = 0;
        var assignmentsDiscovered = 0;
        var assignmentDetailsInspected = 0;
        var assignmentDetailsFailed = 0;
        var sessionExpiredDuringScan = false;
        if (coursePaginationTruncated) logger.LogWarning("Moodle course pagination reached its safety limit; assignment results may be partial.");
        var courseOrdinal = 0;
        foreach (var course in distinctCourses)
        {
            courseOrdinal++;
            var stage = "course-id";
            var courseFailed = false;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var courseUri = new Uri(course.Href);
                var courseId = System.Web.HttpUtility.ParseQueryString(courseUri.Query).Get("id");
                if (!int.TryParse(courseId, out var id)) { failures++; coursesFailed++; logger.LogWarning("Moodle assignment stage {Stage}: could not read course id for course #{CourseOrdinal}.", "course-id", courseOrdinal); continue; }
                var indexUrl = new Uri(options.Value.BaseUrl, $"mod/assign/index.php?id={id}");
                var courseActivityUrl = new Uri(options.Value.BaseUrl, $"course/view.php?id={id}");
                stage = "course-page-navigation";
                logger.LogInformation("Moodle assignment stage {Stage}: opening course page for course #{CourseOrdinal}; URL {Url}.",
                    "course-page-navigation", courseOrdinal, SafeUrl(courseActivityUrl.ToString()));
                var coursePageResponse = await page.GotoAsync(courseActivityUrl.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
                logger.LogInformation("Moodle course page result for course #{CourseOrdinal}: final URL {FinalUrl}; page title {PageTitle}; HTTP status {StatusCode}.",
                    courseOrdinal, SafeUrl(page.Url), await page.TitleAsync(), coursePageResponse?.Status.ToString() ?? "unavailable");
                if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                {
                    failures++;
                    coursesFailed++;
                    sessionExpiredDuringScan = true;
                    logger.LogWarning("Moodle session expired or left the university host while opening course #{CourseOrdinal}; preserving assignments already collected.", courseOrdinal);
                    break;
                }
                if (coursePageResponse?.Status is >= 400)
                {
                    failures++;
                    coursesFailed++;
                    logger.LogWarning("Moodle course page returned HTTP {StatusCode} for course #{CourseOrdinal}; it was not treated as an empty course.", coursePageResponse.Status, courseOrdinal);
                    continue;
                }
                stage = "course-page-dom";
                var coursePageLinks = await ReadVisibleAssignmentLinksAsync(page);
                var indexData = new AssignmentIndexPageResult([], false, false);
                try
                {
                    stage = "assignment-index-pagination";
                    logger.LogInformation("Moodle assignment stage {Stage}: checking the course assignment index for course #{CourseOrdinal}; URL {Url}.",
                        "assignment-index-navigation", courseOrdinal, SafeUrl(indexUrl.ToString()));
                    var indexResult = await ReadAssignmentLinksAsync(page, indexUrl, cancellationToken);
                    if (indexResult is null)
                    {
                        failures++;
                        coursesFailed++;
                        sessionExpiredDuringScan = true;
                        logger.LogWarning("Moodle session expired while opening the assignment index for course #{CourseOrdinal}; preserving assignments already collected.", courseOrdinal);
                        break;
                    }
                    indexData = indexResult;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failures++;
                    courseFailed = true;
                    logger.LogWarning("Moodle assignment index failed for course #{CourseOrdinal} ({ExceptionType}); safe message: {SafeMessage}.",
                        courseOrdinal, exception.GetType().Name, SafeExceptionMessage(exception));
                }
                var allCourseLinks = coursePageLinks.Concat(indexData.Links)
                    .Select(link => new MoodleAssignmentLink(link.Href, link.Title));
                var normalizedCourseLinks = MoodleAssignmentExtractor.NormalizeLinks(allCourseLinks, options.Value.BaseUrl)
                    .Select(link => new AssignmentLink { Href = link.Href, Title = link.Title }).ToArray();
                indexData = new AssignmentIndexPageResult(normalizedCourseLinks, indexData.Truncated,
                    indexData.Recognized || coursePageLinks.Length > 0);
                if (indexData.Truncated) { failures++; courseFailed = true; }
                if (!indexData.Recognized)
                {
                    failures++;
                    courseFailed = true;
                    logger.LogWarning("Moodle assignment stage {Stage}: neither assignment links nor a recognized empty state appeared for course #{CourseOrdinal}; final URL {FinalUrl}; page title {PageTitle}.",
                        "assignment-index-dom", courseOrdinal, SafeUrl(page.Url), await page.TitleAsync());
                    coursesFailed++;
                    continue;
                }
                recognizedCoursePages++;
                coursesInspected++;
                assignmentsDiscovered += indexData.Links.Length;
                if (indexData.Links.Length == 0 && !courseFailed) coursesWithoutAssignments++;
                logger.LogInformation("Moodle assignment stage {Stage}: detected {AssignmentLinkCount} assignment activities in course #{CourseOrdinal}.",
                    "assignment-link-discovery", indexData.Links.Length, courseOrdinal);
                foreach (var link in indexData.Links)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage = "assignment-details";
                    try
                    {
                        var assignment = await ReadAssignmentDetailAsync(page, link, course.Name, cancellationToken);
                        if (assignment is not null)
                        {
                            collected.Add(assignment);
                            assignmentDetailsInspected++;
                        }
                        else
                        {
                            failures++;
                            assignmentDetailsFailed++;
                            if (page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
                            {
                                courseFailed = true;
                                sessionExpiredDuringScan = true;
                                logger.LogWarning("Moodle session expired while inspecting assignment details for course #{CourseOrdinal}; stopping further navigation and preserving collected assignments.", courseOrdinal);
                                break;
                            }
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        failures++;
                        assignmentDetailsFailed++;
                        logger.LogWarning("Moodle assignment details failed for course #{CourseOrdinal} ({ExceptionType}); safe message: {SafeMessage}.",
                            courseOrdinal, exception.GetType().Name, SafeExceptionMessage(exception));
                    }
                }
                if (courseFailed) coursesFailed++;
                if (sessionExpiredDuringScan) break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures++;
                coursesFailed++;
                logger.LogWarning("Moodle assignment retrieval failed at stage {Stage} for course #{CourseOrdinal} ({ExceptionType}); safe message: {SafeMessage}. Stack trace: {StackTrace}",
                    stage, courseOrdinal, exception.GetType().Name, SafeExceptionMessage(exception), exception.StackTrace);
            }
        }

        if (sessionExpiredDuringScan) coursesFailed += distinctCourses.Count - courseOrdinal;

        var assignments = MoodleAssignmentExtractor.Deduplicate(collected);
        var summary = new MoodleAssignmentRetrievalSummary(selectedCourseId.HasValue ? 1 : distinctCourses.Count,
            selectedCourseId.HasValue || !coursePaginationTruncated && !coursePaginationFailed,
            coursesInspected, coursesWithoutAssignments, coursesFailed, assignmentsDiscovered, assignmentDetailsInspected, assignmentDetailsFailed);
        var result = MoodleAssignmentExtractor.CreateResult(assignments, failures, recognizedCoursePages > 0) with { Summary = summary };
        logger.LogInformation("Moodle assignment retrieval completed: result {ResultKind}; courses total {TotalCourses}, inspected {CoursesInspected}, empty {CoursesWithoutAssignments}, failed {CoursesFailed}; assignments discovered {AssignmentsDiscovered}, detail pages inspected {DetailsInspected}, failed {DetailsFailed}; extracted {ExtractedAssignmentCount}; other failures {FailureCount}.",
            result.Kind, summary.TotalCourses, summary.CoursesInspected, summary.CoursesWithoutAssignments, summary.CoursesFailed,
            summary.AssignmentsDiscovered, summary.AssignmentDetailsInspected, summary.AssignmentDetailsFailed, result.Assignments.Count, failures);
        return result;
    }

    private async Task<AssignmentLink[]> ReadVisibleAssignmentLinksAsync(IPage page, bool waitForVisible = true)
    {
        var selector = "a[href*='/mod/assign/view.php?id=']";
        var links = page.Locator(selector).Visible;
        if (waitForVisible)
        {
            try { await links.First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }); }
            catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
            {
                // No activity links may be valid on a course page; the assignment index is checked afterward.
            }
        }
        var found = await links.EvaluateAllAsync<AssignmentLink[]>("els => els.map(a => ({ href: a.href, title: (a.innerText || a.getAttribute('aria-label') || a.getAttribute('title') || '').trim() })).filter(x => x.href)");
        return MoodleAssignmentExtractor.NormalizeLinks(
                found.Select(link => new MoodleAssignmentLink(link.Href, link.Title)), options.Value.BaseUrl)
            .Select(link => new AssignmentLink { Href = link.Href, Title = link.Title })
            .ToArray();
    }

    private async Task<AssignmentIndexPageResult?> ReadAssignmentLinksAsync(IPage page, Uri firstPage, CancellationToken cancellationToken)
    {
        var found = new List<AssignmentLink>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recognized = false;
        Uri? next = firstPage;
        for (var pageNumber = 0; next is not null && pageNumber < 50; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = next;
            next = null;
            if (!visited.Add(current.AbsoluteUri)) break;
            var response = await page.GotoAsync(current.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
            logger.LogInformation("Moodle assignment index page loaded; HTTP status {StatusCode}; pagination page {PageNumber}.", response?.Status.ToString() ?? "unavailable", pageNumber + 1);
            if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase)) return null;
            if (response?.Status is >= 400) throw new InvalidOperationException("Moodle assignment index returned an unsuccessful HTTP status.");
            await page.Locator("a[href*='/mod/assign/view.php?id='], .generaltable, [data-region='assignments'], .activity-list").First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 7_000 }).ContinueOnTimeout();
            var pageLinks = await ReadVisibleAssignmentLinksAsync(page, waitForVisible: false);
            found.AddRange(pageLinks);
            var hasAssignmentTable = await page.Locator(".generaltable, [data-region='assignments'], .activity-list").CountAsync() > 0;
            var hasEmptyMessage = await HasExplicitEmptyAssignmentMessageAsync(page);
            recognized |= pageLinks.Length > 0 || hasAssignmentTable || hasEmptyMessage;
            var nextLink = page.Locator(".pagination a[rel='next'], nav[aria-label*='pagination' i] a[aria-label*='next' i], nav[aria-label*='التصفح'] a[aria-label*='التالي'], a[aria-label='Next page'], a[aria-label='الصفحة التالية']");
            var nextHref = await nextLink.CountAsync() > 0 ? await nextLink.First.GetAttributeAsync("href") : null;
            if (!string.IsNullOrWhiteSpace(nextHref) && Uri.TryCreate(current, nextHref, out var nextUri) && IsUniversityHost(nextUri.ToString())) next = nextUri;
        }
        var truncated = next is not null;
        if (truncated) logger.LogWarning("Moodle assignment index pagination reached its safety limit; collected records may be partial.");
        var links = MoodleAssignmentExtractor.NormalizeLinks(
                found.Select(link => new MoodleAssignmentLink(link.Href, link.Title)), options.Value.BaseUrl)
            .Select(link => new AssignmentLink { Href = link.Href, Title = link.Title }).ToArray();
        return new AssignmentIndexPageResult(links, truncated, recognized);
    }

    private static async Task<bool> HasExplicitEmptyAssignmentMessageAsync(IPage page)
    {
        var body = await page.Locator("body").InnerTextAsync();
        return body.Contains("no assignments", StringComparison.OrdinalIgnoreCase)
            || body.Contains("no activities", StringComparison.OrdinalIgnoreCase)
            || body.Contains("there are no assignments", StringComparison.OrdinalIgnoreCase)
            || body.Contains("لا توجد واجبات", StringComparison.OrdinalIgnoreCase)
            || body.Contains("لا يوجد واجبات", StringComparison.OrdinalIgnoreCase)
            || body.Contains("لا توجد تكليفات", StringComparison.OrdinalIgnoreCase)
            || body.Contains("لا توجد أنشطة", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<MoodleAssignment?> ReadAssignmentDetailAsync(IPage page, AssignmentLink link, string courseName, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(link.Href, UriKind.Absolute, out var uri) || !IsUniversityHost(uri.ToString())) return null;
        var response = await page.GotoAsync(uri.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 20_000 });
        logger.LogInformation("Moodle assignment details page loaded; HTTP status {StatusCode}.", response?.Status.ToString() ?? "unavailable");
        if (!IsUniversityHost(page.Url) || page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase) || response?.Status is >= 400) return null;
        try { await page.Locator("#page-mod-assign-view, [data-region='assignment-info'], .activity-header, .submissionstatustable, .activity-dates").First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5_000 }); }
        catch (TimeoutException) { /* Still inspect the page snapshot; Moodle may use a delayed or different theme layout. */ }
        catch (PlaywrightException) { /* Still inspect the page snapshot; course details may use another theme layout. */ }
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 4_000 }).ContinueOnTimeout();

        var dataJson = await page.EvaluateAsync<string>("""
        () => {
          const text = e => (e?.innerText || e?.textContent || '').replace(/\s+/g, ' ').trim();
          const title = text(document.querySelector('h1')) || text(document.querySelector('[data-region="activity-header"] h1'));
          const body = text(document.body);
          const bodyLines = (document.body?.innerText || '').split(/\r?\n/).flatMap(line => line.split('\t')).map(line => line.replace(/\s+/g, ' ').trim()).filter(Boolean);
          const timeValues = [...document.querySelectorAll('time[datetime], time[data-timestamp]')].map(e => ({ label: text(e.parentElement?.parentElement || e.parentElement), value: e.getAttribute('datetime') || e.getAttribute('data-timestamp') }));
          // Moodle themes/plugins may omit the standard table classes; include all semantic table rows.
          const rowElements = [...new Set(document.querySelectorAll('tr, [role="row"]'))];
          const rows = rowElements.map(r => {
            const cells = [...r.querySelectorAll(':scope > th, :scope > td, :scope > [role="rowheader"], :scope > [role="cell"]')];
            const labelCell = cells.find(c => c.tagName === 'TH' || c.getAttribute('role') === 'rowheader') || cells[0];
            const valueCells = cells.filter(c => c !== labelCell);
            const label = text(labelCell) || text(r.querySelector('.col-1, dt'));
            const value = valueCells.map(text).filter(Boolean).join(' ') || text(r.querySelector('.col-2, dd'));
            const time = r.querySelector('time[datetime], time[data-timestamp]');
            const timestamp = r.querySelector('[data-timestamp]')?.getAttribute('data-timestamp');
            return { label, value, iso: time?.getAttribute('datetime') || time?.getAttribute('data-timestamp') || timestamp || null };
          }).filter(r => r.label);
          for (const term of document.querySelectorAll('dl')) {
            const terms = [...term.querySelectorAll(':scope > dt')];
            for (const dt of terms) {
              const dd = dt.nextElementSibling;
              if (dd?.tagName === 'DD') rows.push({ label: text(dt), value: text(dd), iso: dd.querySelector('time[datetime]')?.getAttribute('datetime') || dd.querySelector('[data-timestamp]')?.getAttribute('data-timestamp') || null });
            }
          }
          // Moodle themes can render assignment dates in the activity header rather than
          // the submission status table. Read each labelled activity-dates item separately.
          for (const container of document.querySelectorAll('.activity-dates, [data-region="activity-dates"]')) {
            const entries = [...container.children].length ? [...container.children] : [container];
            for (const entry of entries) {
              const labelNode = entry.querySelector('strong, b, dt, .activity-date-label');
              let label = text(labelNode).replace(/[：:]$/, '').trim();
              let value = '';
              if (labelNode) {
                const copy = entry.cloneNode(true);
                const copyLabel = copy.querySelector('strong, b, dt, .activity-date-label');
                copyLabel?.remove();
                value = text(copy);
              } else {
                const parts = text(entry).split(/[：:]/, 2);
                if (parts.length === 2) [label, value] = parts.map(part => part.trim());
              }
              const time = entry.querySelector('time[datetime], time[data-timestamp]');
              const timestamp = entry.querySelector('[data-timestamp]')?.getAttribute('data-timestamp');
              if (label && (value || time || timestamp))
                rows.push({ label, value: value || text(time), iso: time?.getAttribute('datetime') || time?.getAttribute('data-timestamp') || timestamp || null });
            }
          }
          for (const element of document.querySelectorAll('[data-due-date], [data-duedate], [data-cutoff-date], [data-cutoffdate]')) {
            const due = element.getAttribute('data-due-date') || element.getAttribute('data-duedate');
            const cutoff = element.getAttribute('data-cutoff-date') || element.getAttribute('data-cutoffdate');
            if (due) rows.push({ label: 'Due date', value: '', iso: due });
            if (cutoff) rows.push({ label: 'Cut-off date', value: '', iso: cutoff });
          }
          const description = text(document.querySelector('.activity-description, [data-region="activity-description"], #intro'));
          return JSON.stringify({ title, body, bodyLines, description, timeValues, rows });
        }
        """);
        var data = MoodleAssignmentExtractor.ParsePageSnapshot(dataJson);
        var statusRows = data.Rows.Where(row => row.Label.Contains("submission status", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("حالة التسليم", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("حالة الإرسال", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("حالة التقديم", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("حالة الواجب", StringComparison.OrdinalIgnoreCase)).ToArray();
        var deadlineRows = data.Rows.Where(row => row.Label.Contains("due", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("deadline", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("موعد", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("تاريخ التسليم", StringComparison.OrdinalIgnoreCase)
                || row.Label.Contains("تاريخ الاستحقاق", StringComparison.OrdinalIgnoreCase)).ToArray();
        var submissionStatusLabelDetected = statusRows.Length > 0
            || data.BodyLines.Any(line => line.Contains("submission status", StringComparison.OrdinalIgnoreCase)
                || line.Contains("حالة التسليم", StringComparison.OrdinalIgnoreCase)
                || line.Contains("حالة الإرسال", StringComparison.OrdinalIgnoreCase)
                || line.Contains("حالة التقديم", StringComparison.OrdinalIgnoreCase)
                || line.Contains("حالة الواجب", StringComparison.OrdinalIgnoreCase));
        var assignment = MoodleAssignmentExtractor.ParseAssignmentPage(data, SafeAssignmentUrl(page.Url), courseName, options.Value.TimeZoneId);
        var statusValues = statusRows.Select(row => row.Value).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var deadlineValues = deadlineRows.Select(row => row.Value).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        logger.LogInformation("Moodle assignment DOM snapshot contains {RowCount} table rows and {BodyLineCount} text lines; status label {StatusLabelDetected} with {StatusValueCount} populated row values (Arabic text {StatusHasArabic}); deadline labels {DeadlineLabelCount} with {DeadlineValueCount} populated row values; parsed status {SubmissionStatus}; deadline state {DeadlineState}.",
            data.Rows.Count, data.BodyLines.Count, submissionStatusLabelDetected, statusValues.Length,
            statusValues.Any(ContainsArabic), deadlineRows.Length, deadlineValues.Length,
            assignment?.Status.ToString() ?? "unavailable", assignment?.DueDateKnowledge.ToString() ?? "unavailable");
        return assignment;
    }

    private static bool ContainsArabic(string value) => value.Any(character => character is >= '\u0600' and <= '\u06FF');

    private sealed class CourseLink { public string Href { get; set; } = ""; public string Name { get; set; } = ""; }
    private sealed class AssignmentLink { public string Href { get; set; } = ""; public string Title { get; set; } = ""; }
    private sealed record AssignmentIndexPageResult(AssignmentLink[] Links, bool Truncated, bool Recognized);
    private static string SafeAssignmentUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return value;
        var id = System.Web.HttpUtility.ParseQueryString(uri.Query).Get("id");
        var builder = new UriBuilder(uri) { Query = string.IsNullOrWhiteSpace(id) ? string.Empty : "id=" + Uri.EscapeDataString(id), Fragment = string.Empty };
        return builder.Uri.AbsoluteUri;
    }

    private async Task<T> WithStoredSessionAsync<T>(StoredMoodleSession stored, Func<IPage, Task<T>> action, CancellationToken cancellationToken)
    {
        logger.LogInformation("Decrypting the saved Moodle browser state in memory.");
        var state = crypto.Decrypt(stored.TelegramUserId, stored.Encrypted);
        logger.LogInformation("Moodle browser state decrypted successfully; values are not logged.");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true, Args = ["--no-sandbox", "--disable-dev-shm-usage"] });
        var context = await browser.NewContextAsync(new BrowserNewContextOptions { StorageState = state });
        var cookies = await context.CookiesAsync();
        using var storage = System.Text.Json.JsonDocument.Parse(state);
        var originCount = storage.RootElement.TryGetProperty("origins", out var origins) && origins.ValueKind == System.Text.Json.JsonValueKind.Array ? origins.GetArrayLength() : 0;
        logger.LogInformation("Playwright context created with persisted storage state (cookie count {CookieCount}, origin count {OriginCount}); cookie values omitted.", cookies.Count, originCount);
        try
        {
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(10_000);
            return await action(page);
        }
        finally { await context.CloseAsync(); }
    }

    private async Task<MoodleLinkResult> ReadCoursesOnPageAsync(IPage page, CancellationToken cancellationToken)
    {
        var result = await ReadCoursesOnPageAttemptAsync(page, cancellationToken);
        if (result.Kind is not (MoodleLinkResultKind.CoursesNotDetected or MoodleLinkResultKind.DashboardRedirect))
            return result;

        logger.LogWarning("Moodle returned a course page without detectable course elements; refreshing the page and retrying course extraction once.");
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        return await ReadCoursesOnPageAttemptAsync(page, cancellationToken);
    }

    private async Task<MoodleLinkResult> ReadCoursesOnPageAttemptAsync(IPage page, CancellationToken cancellationToken)
    {
        // A newly restored context starts at about:blank. Always derive the target from configured Moodle BaseUrl.
        var target = MoodleCoursePageUrl.FromBaseUrl(options.Value.BaseUrl);
        logger.LogInformation("Navigating Playwright to Moodle courses page {TargetUrl}.", SafeUrl(target.ToString()));
        var response = await page.GotoAsync(target.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 25_000 });
        var statusCode = response?.Status;
        logger.LogInformation("Moodle courses navigation completed: final URL {FinalUrl}; HTTP status {StatusCode}.", SafeUrl(page.Url), statusCode?.ToString() ?? "unavailable");

        if (!IsUniversityHost(page.Url))
        {
            logger.LogWarning("Moodle courses navigation left the university domain; final URL {FinalUrl}.", SafeUrl(page.Url));
            return new(MoodleLinkResultKind.UnexpectedRedirect, [], false);
        }
        if (page.Url.Contains("/login/", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Restored Moodle session was redirected to the login page.");
            return new(MoodleLinkResultKind.Expired, [], false);
        }
        if (statusCode is >= 400)
        {
            logger.LogWarning("Moodle courses endpoint returned HTTP {StatusCode}.", statusCode);
            return new(MoodleLinkResultKind.Unavailable, [], false);
        }

        const string linksSelector = "a[href*='course/view.php']";
        var links = page.Locator(linksSelector).Visible;
        try
        {
            await links.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 12_000 });
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Moodle courses page showed no visible course link within 12 seconds; final URL {FinalUrl}; page title {PageTitle}. Inspecting the DOM summary instead of treating it as an empty course list.",
                SafeUrl(page.Url), await page.TitleAsync());
        }
        catch (PlaywrightException)
        {
            // Some Moodle pages render the course list asynchronously; collect a safe DOM summary below.
        }

        var linkCount = await links.CountAsync();
        var legacyCardCount = await page.Locator(".coursebox").CountAsync();
        var dashboardCardCount = await page.Locator(".dashboard-card").CountAsync();
        var courseContentCount = await page.Locator("[data-region='course-content-item'], [data-region='course-content'] .card").CountAsync();
        logger.LogInformation("Moodle course DOM summary: matching course links {LinkCount}, legacy cards {LegacyCardCount}, dashboard cards {DashboardCardCount}, course content items {CourseContentCount}.", linkCount, legacyCardCount, dashboardCardCount, courseContentCount);

        if (linkCount == 0)
        {
            var pagePath = new Uri(page.Url).AbsolutePath;
            logger.LogWarning("No recognized course links appeared after waiting for dynamic content. Page path: {PagePath}; candidate counts: legacy={LegacyCount}, dashboard={DashboardCount}, content={ContentCount}.", SafePath(pagePath), legacyCardCount, dashboardCardCount, courseContentCount);
            if (await HasExplicitEmptyCourseMessageAsync(page))
            {
                logger.LogInformation("Moodle displayed an explicit empty-course message.");
                return new(MoodleLinkResultKind.NoCourses, [], true);
            }
            if (pagePath.TrimEnd('/').Equals("/my", StringComparison.OrdinalIgnoreCase)
                || pagePath.Equals("/my/index.php", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Moodle redirected the courses request to the dashboard without rendering course links.");
                return new(MoodleLinkResultKind.DashboardRedirect, [], false);
            }
            return new(MoodleLinkResultKind.CoursesNotDetected, [], false);
        }

        var names = MoodleCourseDomExtractor.NormalizeNames(await links.AllInnerTextsAsync());
        logger.LogInformation("Moodle course extraction completed; extracted {CourseCount} course names.", names.Count);
        return names.Count == 0
            ? new(MoodleLinkResultKind.CoursesNotDetected, [], false)
            : new(MoodleLinkResultKind.Success, names, true);
    }

    private static async Task<bool> HasExplicitEmptyCourseMessageAsync(IPage page)
    {
        var emptyMessage = page.Locator("[data-region='empty-message'], .empty-state, .no-courses");
        if (await emptyMessage.CountAsync() > 0)
        {
            var text = string.Join(" ", await emptyMessage.AllInnerTextsAsync());
            if (ContainsExplicitEmptyMessage(text)) return true;
        }

        var alerts = page.Locator("[role='alert'], .alert-info");
        var alertText = string.Join(" ", await alerts.AllInnerTextsAsync());
        return ContainsExplicitEmptyMessage(alertText);
    }

    private static bool ContainsExplicitEmptyMessage(string text) =>
        text.Contains("you are not enrolled in any courses", StringComparison.OrdinalIgnoreCase)
        || text.Contains("no courses available", StringComparison.OrdinalIgnoreCase)
        || text.Contains("no courses found", StringComparison.OrdinalIgnoreCase)
        || text.Contains("لا توجد مساقات", StringComparison.OrdinalIgnoreCase)
        || text.Contains("لا يوجد مساقات", StringComparison.OrdinalIgnoreCase)
        || text.Contains("لا توجد مقررات", StringComparison.OrdinalIgnoreCase);

    private static string SafeUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "unavailable";
        // Keep origin and path for redirect diagnosis; never include user info, query, or fragment values.
        return $"{uri.Scheme}://{uri.Host}{SafePath(uri.AbsolutePath)}";
    }

    private static string SafePath(string path) =>
        System.Text.RegularExpressions.Regex.Replace(path, @"/(?=[A-Za-z0-9_-]{20,}(?:/|$))[A-Za-z0-9_-]+", "/[redacted]");

    private static string SafeExceptionMessage(Exception exception)
    {
        var message = System.Text.RegularExpressions.Regex.Replace(
            exception.Message,
            @"https?://[^\s""'<>]+",
            match => SafeUrl(match.Value.TrimEnd(',', '.', ')', ']')));
        return System.Text.RegularExpressions.Regex.Replace(
            message,
            @"(?i)\b(password|passwd|token|cookie|set-cookie|authorization|sesskey|session|samlresponse|assertion)\b\s*[:=]\s*[^,;\s&]+",
            "$1=[redacted]");
    }

    private static async Task<bool> HasInteractiveChallengeAsync(IPage page)
    {
        if (await page.Locator("iframe[src*='captcha' i], iframe[title*='captcha' i], .g-recaptcha, [id*='captcha' i], input[name*='otp' i], input[name*='totp' i]").CountAsync() > 0) return true;
        var text = await page.Locator("body").InnerTextAsync();
        return text.Contains("multi-factor", StringComparison.OrdinalIgnoreCase)
            || text.Contains("verification code", StringComparison.OrdinalIgnoreCase)
            || text.Contains("رمز التحقق", StringComparison.OrdinalIgnoreCase)
            || text.Contains("رمز المصادقة", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUniversityHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        return uri.Host.Equals("iugaza.edu.ps", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".iugaza.edu.ps", StringComparison.OrdinalIgnoreCase);
    }
}

internal static class PlaywrightTaskExtensions
{
    public static async Task ContinueOnTimeout(this Task task)
    {
        try { await task; }
        catch (TimeoutException) { }
        catch (PlaywrightException) { }
    }

    public static async Task<string?> ContinueWithOnTimeout(this Task<string?> task)
    {
        try { return await task; }
        catch (TimeoutException) { return null; }
        catch (PlaywrightException) { return null; }
    }
}
