using System.Collections.Concurrent;
using System.Security.Cryptography;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Wawshni.Bot.Moodle;
using Wawshni.Bot.Security;
using Wawshni.Bot.Users;
using Wawshni.Bot.Services;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.ReplyMarkups;

namespace Wawshni.Bot.Handlers;

public sealed class MessageHandler(
    TelegramUserAuthorization authorization,
    TelegramUserRepository users,
    IOptions<MoodleOptions> moodleOptions,
    MoodleBrowserService moodleBrowser,
    GeminiChatService geminiChat,
    MoodleSessionRepository sessions,
    IOptions<BotContactOptions> botContact,
    ProjectDeploymentService deployments,
    ILogger<MessageHandler> logger)
{
    private const long MaxImageBytes = 10 * 1024 * 1024;
    private const long MaxAudioBytes = 10 * 1024 * 1024;
    private const long MaxAssignmentFileBytes = 20 * 1024 * 1024;
    private const string ImageAnalysisHelp = "ابعت صورة واسألني عنها، وبحللها لك. الصور تُرسل لخدمة Gemini للتحليل؛ تجنب إرسال صور حساسة أو خاصة.";
    private const string VoiceHelp = "ابعتلي رسالة صوتية، بفهمها وبرد عليك بشكل طبيعي 🎙️ الصوت يُرسل لخدمة المساعد لتفريغه؛ تجنب إرسال معلومات حساسة.";
    private string RejectedAccessNotice => botContact.Value.RejectedAccessNotice;
    private readonly ConcurrentDictionary<long, LinkFlow> _flows = new();
    private readonly ConcurrentDictionary<long, AssignmentCoursePicker> _assignmentCoursePickers = new();
    private readonly ConcurrentDictionary<long, AssignmentCoursePicker> _examCoursePickers = new();
    private readonly ConcurrentDictionary<long, StudyView> _studyViews = new();
    private readonly ConcurrentDictionary<long, AssignmentSubmissionFlow> _assignmentSubmissionFlows = new();
    private readonly ConcurrentDictionary<long, MessageRelayFlow> _messageRelayFlows = new();
    private readonly HashSet<int> _deploymentMessages = [];
    private readonly ConcurrentDictionary<long, DeploymentPicker> _deploymentPickers = new();
    private const string RelayNoticeHeader = "📨 رسالة جديدة عبر وشوشني";
    internal const string AdministratorReplyHeader = "💌 رد من المهندس محمد:";
    internal const string AdministratorReplyNotice = AdministratorReplyHeader + "\nللرد، اختار Reply على هاي الرسالة واكتب ردّك.";
    private const string RelayReplyHint = "للرد: اختار Reply على هاي الرسالة واكتب ردّك.";
    private readonly ConcurrentDictionary<long, AdminReplyFlow> _adminReplyFlows = new();
    private readonly ConcurrentDictionary<long, RelayedMessageRecipient> _lastRelayedRecipients = new();
    private readonly ConcurrentDictionary<long, LegacyReplyConfirmation> _legacyReplies = new();

    public async Task<bool> TrackRelayedMessageAsync(long botId, long administratorId, long senderId, int administratorMessageId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await users.SaveRelayReplyAsync(botId, administratorId, administratorMessageId, senderId, cancellationToken))
                return true;
            logger.LogWarning("Ignored an attempt to change the recipient of a saved Telegram reply route.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Could not persist the Telegram reply route ({ExceptionType}).", exception.GetType().Name);
        }
        return false;
    }

    public async Task TrackAdministratorReplyAsync(long botId, long userChatId, long administratorId, int messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await users.SaveRelayReplyAsync(botId, userChatId, messageId, administratorId, cancellationToken))
                logger.LogWarning("Ignored an attempt to change the administrator of a saved Telegram reply route.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Could not persist the route back to the Telegram administrator ({ExceptionType}).", exception.GetType().Name);
        }
    }

    public async Task HandleAsync(
        Message message,
        Func<long, string, CancellationToken, Task> reply,
        Func<long, int, CancellationToken, Task> delete,
        Func<string, long, CancellationToken, Task<byte[]>> downloadImage,
        Func<long, string, Guid, CancellationToken, Task> adminRequest,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> coursePicker,
        Func<long, Message, string, CancellationToken, Task> relayMessageToAdmin,
        Func<long, Message, CancellationToken, Task> relayMessageToUser,
        CancellationToken cancellationToken,
        string? botUsername = null,
        long? botId = null)
    {
        if (message.From is null || message.Chat is null) return;
        var imageAttachment = GetImageAttachment(message);
        var audioAttachment = GetAudioAttachment(message);
        var userId = message.From.Id;
        if (await authorization.IsBlockedAsync(userId, cancellationToken))
        {
            if (message.Chat.Type == ChatType.Private)
                await SafeReply(message.Chat.Id, "تم تعليق إمكانية استخدامك للبوت. تواصل مع مسؤول وشوشني إذا كنت تعتقد أن هذا خطأ.", reply, cancellationToken);
            return;
        }
        try { await users.RecordActivityAsync(userId, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { logger.LogDebug("Could not update dashboard last-activity time ({ExceptionType}).", exception.GetType().Name); }
        var isAdmin = await authorization.IsAdminAsync(userId, cancellationToken);
        if (string.IsNullOrWhiteSpace(message.Text) && imageAttachment is null && audioAttachment is null && message.Document is null
            && message.Video is null && message.VideoNote is null && message.Animation is null && message.Audio is null)
        {
            if (!isAdmin)
            {
                var status = await authorization.GetStatusAsync(userId, cancellationToken);
                await SafeReply(message.Chat.Id, status is null
                    ? "لإنشاء طلب انضمامك إلى وشوشني، أرسل /start أولاً."
                    : status == TelegramRegistrationStatus.Pending
                        ? "طلبك قيد مراجعة المسؤول. أرسل /my_access لمعرفة الحالة."
                        : status == TelegramRegistrationStatus.Rejected
                            ? RejectedAccessNotice
                            : "أرسل /help لعرض الأوامر المتاحة.", reply, cancellationToken);
            }
            return;
        }
        if (message.Chat.Type != ChatType.Private)
        {
            await SafeReply(message.Chat.Id, "استخدم البوت في محادثة خاصة لإدارة حسابك.", reply, cancellationToken);
            return;
        }

        var messageText = message.Text?.Trim() ?? "";
        var command = messageText.Split(' ', 2)[0].Split('@', 2)[0].ToLowerInvariant();
        if (isAdmin)
        {
            if (!command.StartsWith('/') && botId is long currentBot && IsReplyToBotInPrivateChat(message, currentBot)
                && message.ReplyToMessage is { } replied)
            {
                var replyRecipient = await FindRelayedRecipientAsync(currentBot, userId, replied.MessageId, cancellationToken);
                if (replyRecipient is not null)
                {
                    _adminReplyFlows.TryRemove(userId, out _);
                    await DeliverAdminReplyAsync(userId, replyRecipient, message, relayMessageToUser, reply, cancellationToken);
                    return;
                }
                if (replied.Text?.StartsWith(RelayNoticeHeader, StringComparison.Ordinal) == true)
                {
                    var legacyId = ReadLegacyRelayRecipient(replied.Text);
                    var sender = legacyId is long senderId
                        ? await users.GetByTelegramIdAsync(senderId, cancellationToken) : null;
                    if (sender is null || !await authorization.IsApprovedAsync(sender.TelegramUserId, cancellationToken))
                    {
                        await SafeReply(message.Chat.Id, "ما قدرت أتحقق من المستلم لهاي الرسالة.", reply, cancellationToken);
                        return;
                    }
                    var name = string.Join(" ", new[] { sender.FirstName, sender.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)));
                    if (string.IsNullOrWhiteSpace(name)) name = sender.Username ?? "المستخدم";
                    var pending = new LegacyReplyConfirmation(Guid.NewGuid(), currentBot, replied.MessageId,
                        sender.TelegramUserId, message, DateTimeOffset.UtcNow.AddMinutes(10));
                    _adminReplyFlows.TryRemove(userId, out _);
                    _legacyReplies[userId] = pending;
                    await coursePicker(message.Chat.Id, $"هاي رسالة قديمة. أكّد إنك بدك تبعت ردّك إلى {name} ({sender.TelegramUserId}).",
                        [("إرسال الرد", $"legacyreply:send:{pending.Id:N}"), ("إلغاء", $"legacyreply:cancel:{pending.Id:N}")], cancellationToken);
                    return;
                }
                await SafeReply(message.Chat.Id, "ما قدرت أحدد مستلم لهاي الرسالة، لذلك ما أرسلت الرد.", reply, cancellationToken);
                return;
            }
            if (_adminReplyFlows.TryGetValue(userId, out var adminReplyFlow))
            {
                if (!command.StartsWith('/') && message.ReplyToMessage is not null)
                {
                    await SafeReply(message.Chat.Id, "هاي الرسالة مش مربوطة بمستلم. اعمل Reply على رسالة الشخص اللي بدك ترد عليه.", reply, cancellationToken);
                    return;
                }
                if (command == "/cancel")
                {
                    _adminReplyFlows.TryRemove(userId, out _);
                    await SafeReply(message.Chat.Id, "تم إلغاء الرد.", reply, cancellationToken);
                    return;
                }
                if (adminReplyFlow.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    _adminReplyFlows.TryRemove(userId, out _);
                    await SafeReply(message.Chat.Id, "انتهت مهلة الرد. استخدم Reply على رسالة المرسل أو اطلب الرد من جديد.", reply, cancellationToken);
                    return;
                }
                if (!HasRelayableContent(message))
                {
                    await SafeReply(message.Chat.Id, "اكتب أو أرسل محتوى الرد، أو /cancel للإلغاء.", reply, cancellationToken);
                    return;
                }
                _adminReplyFlows.TryRemove(userId, out _);
                await DeliverAdminReplyAsync(userId, adminReplyFlow.Recipient, message, relayMessageToUser, reply, cancellationToken);
                return;
            }
            if (IsAdminReplyRequest(messageText))
            {
                if (_lastRelayedRecipients.TryGetValue(userId, out var latest) && latest.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    _adminReplyFlows[userId] = new AdminReplyFlow(latest, DateTimeOffset.UtcNow.AddMinutes(10));
                    await SafeReply(message.Chat.Id, "أكيد، اكتب أو أرسل الآن الرد الذي أوصّله لصاحب آخر رسالة وصلتك. /cancel للإلغاء.", reply, cancellationToken);
                }
                else
                {
                    await SafeReply(message.Chat.Id, "ما عندي رسالة حديثة أحدد صاحبها. اضغط Reply مباشرة على رسالة المرسل التي وصلتك، أو استخدم /reply <telegram_user_id> نص الرسالة.", reply, cancellationToken);
                }
                return;
            }
        }
        if (!isAdmin && !command.StartsWith('/') && botId is long replyBotId
            && IsReplyToBotInPrivateChat(message, replyBotId) && message.ReplyToMessage is { } repliedToAdmin)
        {
            var savedAdmin = await users.FindRelayReplyAsync(replyBotId, userId, repliedToAdmin.MessageId, cancellationToken);
            if (savedAdmin is not long configuredAdmin || configuredAdmin != authorization.AdministratorId)
            {
                if (savedAdmin is not null || IsAdministratorReplyNotice(repliedToAdmin.Text) || _messageRelayFlows.ContainsKey(userId))
                {
                    await SafeReply(message.Chat.Id, "ما قدرت أتحقق من المستلم. اعمل Reply على رسالة جديدة من محمد.", reply, cancellationToken);
                    return;
                }
            }
            else
            {
                if (!await authorization.IsApprovedAsync(userId, cancellationToken))
                {
                    await SafeReply(message.Chat.Id, "إرسال الرد متاح للحسابات المعتمدة. أرسل /my_access لمعرفة حالتك.", reply, cancellationToken);
                    return;
                }
                if (_flows.ContainsKey(userId))
                {
                    await SafeReply(message.Chat.Id, "كمّل ربط Moodle أو أرسل /cancel أولاً، وبعدها ابعت ردّك لمحمد.", reply, cancellationToken);
                    return;
                }
                if (!HasRelayableContent(message))
                {
                    await SafeReply(message.Chat.Id, "ابعث نص أو مرفق كـ Reply على رسالة محمد.", reply, cancellationToken);
                    return;
                }
                try
                {
                    await relayMessageToAdmin(configuredAdmin, message, BuildRelayNotice(message, "رد على رسالتك"), cancellationToken);
                    _messageRelayFlows.TryRemove(userId, out _);
                    await SafeReply(message.Chat.Id, "وصل ردّك للمهندس محمد 💌", reply, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Could not relay a Telegram reply to the administrator ({ExceptionType}).", exception.GetType().Name);
                    await SafeReply(message.Chat.Id, "تعذر إيصال ردّك. جرّب تعمل Reply مرة ثانية.", reply, cancellationToken);
                }
                return;
            }
        }
        if (_messageRelayFlows.TryGetValue(userId, out var relayFlow))
        {
            if (command == "/cancel")
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "تم إلغاء إرسال الرسالة للمسؤول.", reply, cancellationToken);
                return;
            }
            if (relayFlow.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "انتهت مهلة إرسال الرسالة. اطلب الإرسال من جديد متى ما بدك.", reply, cancellationToken);
                return;
            }
        }
        if (isAdmin)
        {
            if (message.Chat.Id == userId && message.ForwardOrigin == null && message.ViaBot == null
                && message.ReplyToMessage == null && !_flows.ContainsKey(userId)
                && !_assignmentSubmissionFlows.ContainsKey(userId)
                && ProjectDeploymentCommand.Parse(command, messageText) is { } deployCommand)
            {
                await HandleProjectDeploymentAsync(deployCommand, message, reply, coursePicker, cancellationToken);
                return;
            }

            if (await HandleAdminCommandAsync(command, messageText, userId, message.Chat.Id, reply, adminRequest, cancellationToken))
                return;
        }

        if (command == "/start")
        {
            var registration = await users.RegisterPendingAsync(userId, message.From.FirstName, message.From.LastName, message.From.Username, cancellationToken);
            switch (registration.User.Status)
            {
                case TelegramRegistrationStatus.Pending:
                    await SafeReply(message.Chat.Id, registration.Created
                        ? "أهلاً بك في وشوشني! 🎓\n\nمساعدك الجامعي الذكي المتصل بمنصة Moodle.\n\nتم استلام طلب انضمامك بنجاح، وطلبك الآن قيد مراجعة المسؤول.\n\nسيتم إشعارك فور اتخاذ قرار بشأن طلبك.\n\nشكراً لاهتمامك باستخدام وشوشني ❤️"
                        : "طلبك قيد مراجعة المسؤول.", reply, cancellationToken);
                    if (registration.Created && authorization.AdministratorId is long adminId)
                    {
                        var name = string.Join(" ", new[] { registration.User.FirstName, registration.User.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                        if (string.IsNullOrWhiteSpace(name)) name = "غير متاح";
                        var username = string.IsNullOrWhiteSpace(registration.User.Username) ? "غير متاح" : "@" + registration.User.Username;
                        var notification = $"🔔 طلب انضمام جديد إلى وشوشني\n\n👤 الاسم: {name}\n🔹 Username: {username}\n🆔 Telegram ID: {userId}\n📅 تاريخ الطلب: {registration.User.RegisteredAt:yyyy-MM-dd HH:mm} UTC\n\nيرجى مراجعة الطلب واتخاذ القرار.";
                        try { await adminRequest(adminId, notification, registration.User.RequestId, cancellationToken); }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        { logger.LogWarning("Could not notify administrator about pending registration ({ExceptionType}); request remains stored.", exception.GetType().Name); }
                    }
                    return;
                case TelegramRegistrationStatus.Approved:
                    await SafeReply(message.Chat.Id, "أهلاً بك في وشوشني. أرسل /link لربط حساب Moodle، أو /help لعرض الأوامر.", reply, cancellationToken);
                    return;
                case TelegramRegistrationStatus.Rejected:
                    await SafeReply(message.Chat.Id, RejectedAccessNotice, reply, cancellationToken);
                    return;
            }
        }

        if (!_flows.ContainsKey(userId) && !_messageRelayFlows.ContainsKey(userId)
            && (command == "/share" || (NaturalLanguageCommandRouter.IsBotShareLinkRequest(messageText)
                && (!_assignmentSubmissionFlows.TryGetValue(userId, out var activeSubmission)
                    || activeSubmission.Step is not (AssignmentSubmissionStep.AwaitingContent or AssignmentSubmissionStep.CollectingFiles)))))
        {
            var shareReply = string.IsNullOrWhiteSpace(botUsername)
                ? "رابط وشوشني مش متاح حالياً."
                : $"تفضل، هاد رابط وشوشني على تيليجرام 👋\nhttps://t.me/{botUsername}";
            await SafeReply(message.Chat.Id, shareReply, reply, cancellationToken);
            return;
        }

        var registrationStatus = await authorization.GetStatusAsync(userId, cancellationToken);
        if (command == "/my_access")
        {
            await SafeReply(message.Chat.Id, AccessStatusText(registrationStatus), reply, cancellationToken);
            return;
        }
        if (command == "/help")
        {
            var help = registrationStatus == TelegramRegistrationStatus.Approved
                ? "الأوامر المتاحة:\n/link — ربط حساب Moodle\n/status — حالة الربط\n/my_courses — مساقاتي الفعلية\n/my_assignments — اختر مساقاً لعرض واجباته ومواعيده\n/submit_assignment — اختيار واجب ورفعه بعد تأكيدك\n/my_exams — اختر مساقاً لعرض اختباراته\n/all_exams — عرض اختبارات جميع المساقات\n/my_week — المطلوب خلال السبعة أيام القادمة\n/reset_chat — مسح سياق المحادثة مع المساعد\n/logout — فصل الحساب وحذف الجلسة\n/cancel — إلغاء العملية الحالية\n/my_access — حالة طلب الانضمام\n\nوتقدر تطلبها بطريقتك، مثل «بدي أربط Moodle»، «ورجيني واجباتي»، «بدي أسلّم واجب»، أو «شو امتحاناتي؟». لإيصال رسالة للمهندس محمد قل «بدي أوصل رسالة لمحمد»، ثم اختار رسالة نصية أو صورة أو ملف أو فيديو أو فويس. بعد الإرسال تقدر تختار «أرسل رسالة أخرى» أو «إنهاء». " + ImageAnalysisHelp + " " + VoiceHelp + " ابعت PDF أو Word (.docx) حتى 20 ميغابايت للتلخيص، وبعدها اسألني عن أي جزئية فيه." + "\nللأسئلة العادية، اكتب أو أرسل سؤالك مباشرة. لا ترسل كلمات مرور أو بيانات حساسة؛ تُرسل رسائلك إلى خدمة المساعد لتوليد الرد."
                : "يمكنك استخدام /my_access لمعرفة حالة طلبك. لإرسال طلب انضمام أو إعادة عرضه أرسل /start.";
            await SafeReply(message.Chat.Id, help, reply, cancellationToken);
            return;
        }
        if (registrationStatus != TelegramRegistrationStatus.Approved)
        {
            _studyViews.TryRemove(userId, out _);
            _flows.TryRemove(userId, out _);
            ClearAssignmentSubmissionFlow(userId);
            _messageRelayFlows.TryRemove(userId, out _);
            var notice = registrationStatus is null
                ? "لإنشاء طلب انضمامك إلى وشوشني، أرسل /start أولاً."
                : registrationStatus == TelegramRegistrationStatus.Pending
                    ? "طلبك قيد مراجعة المسؤول. أرسل /my_access لمعرفة الحالة."
                    : RejectedAccessNotice;
            await SafeReply(message.Chat.Id, notice, reply, cancellationToken);
            return;
        }
        if (_messageRelayFlows.TryGetValue(userId, out relayFlow))
        {
            if (relayFlow.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "انتهت مهلة إرسال الرسالة. اطلب الإرسال من جديد متى ما بدك.", reply, cancellationToken);
                return;
            }
            if (messageText == "/cancel")
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "تم إنهاء إرسال الرسائل للمسؤول.", reply, cancellationToken);
                return;
            }
            if (messageText.StartsWith('/'))
            {
                await SafeReply(message.Chat.Id, "ابعث المحتوى الذي تريد إيصاله، أو /cancel للإلغاء.", reply, cancellationToken);
                return;
            }
            if (relayFlow.ContentType is null)
            {
                await SafeReply(message.Chat.Id, "اختار نوع الرسالة من الأزرار أولاً، أو /cancel للإلغاء.", reply, cancellationToken);
                return;
            }
            if (!MatchesRelayContentType(message, relayFlow.ContentType.Value))
            {
                await SafeReply(message.Chat.Id, RelayContentMismatchText(relayFlow.ContentType.Value), reply, cancellationToken);
                return;
            }
            if (!await authorization.IsApprovedAsync(userId, cancellationToken))
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "حسابك لم يعد معتمداً، لذلك لم أرسل الرسالة.", reply, cancellationToken);
                return;
            }
            if (authorization.AdministratorId is not long recipientId)
            {
                _messageRelayFlows.TryRemove(userId, out _);
                await SafeReply(message.Chat.Id, "تعذر تحديد مسؤول البوت حالياً. جرّب لاحقاً.", reply, cancellationToken);
                return;
            }
            _messageRelayFlows.TryRemove(userId, out _);
            var relayDelivered = false;
            try
            {
                var details = BuildRelayNotice(message, RelayContentTypeArabic(relayFlow.ContentType.Value));
                await relayMessageToAdmin(recipientId, message, details, cancellationToken);
                relayDelivered = true;
                var recipient = new RelayedMessageRecipient(recipientId, userId, DateTimeOffset.UtcNow.AddDays(7));
                _lastRelayedRecipients[recipientId] = recipient;
                var nextRelayRequest = Guid.NewGuid();
                _messageRelayFlows[userId] = new MessageRelayFlow(nextRelayRequest, null, DateTimeOffset.UtcNow.AddMinutes(10));
                var nextChoices = new (string Text, string CallbackData)[]
                {
                    ("➕ أرسل رسالة أخرى", $"relayagain:{nextRelayRequest:N}"),
                    ("✅ إنهاء", $"relayfinish:{nextRelayRequest:N}")
                };
                await coursePicker(message.Chat.Id, "وصلت رسالتك للمهندس محمد 💌 هل تريد إرسال رسالة أخرى؟", nextChoices, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Could not relay a user message to the configured administrator ({ExceptionType}); content and identifiers omitted.", exception.GetType().Name);
                if (relayDelivered)
                {
                    _messageRelayFlows.TryRemove(userId, out _);
                    await SafeReply(message.Chat.Id, "وصلت رسالتك للمسؤول 💌 لكن تعذر عرض قائمة المتابعة. إذا أردت إرسال رسالة أخرى، اطلب ذلك مني من جديد.", reply, cancellationToken);
                }
                else
                {
                    _messageRelayFlows[userId] = relayFlow with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
                    await SafeReply(message.Chat.Id, "تعذر إيصال الرسالة حالياً. اختيار النوع ما زال محفوظاً؛ أرسل المحتوى نفسه مرة أخرى بعد قليل أو استخدم /cancel للإلغاء.", reply, cancellationToken);
                }
            }
            return;
        }
        if (!command.StartsWith('/') && _assignmentSubmissionFlows.TryGetValue(userId, out var submissionFlow)
            && submissionFlow.Step is AssignmentSubmissionStep.AwaitingContent or AssignmentSubmissionStep.CollectingFiles)
        {
            await ReceiveAssignmentSubmissionContentAsync(message, submissionFlow, downloadImage, reply, coursePicker, cancellationToken);
            return;
        }
        if (message.Document is { } studyFile && imageAttachment == null && audioAttachment == null)
        {
            if (_flows.ContainsKey(userId) || _assignmentSubmissionFlows.ContainsKey(userId))
            {
                await SafeReply(message.Chat.Id, "كمّل العملية الحالية أو أرسل /cancel قبل تحليل المستند.", reply, cancellationToken);
                return;
            }
            var extension = Path.GetExtension(studyFile.FileName)?.ToLowerInvariant();
            var pdf = extension == ".pdf" || studyFile.MimeType == "application/pdf";
            if (!pdf && extension != ".docx" && studyFile.MimeType != "application/vnd.openxmlformats-officedocument.wordprocessingml.document")
            {
                await SafeReply(message.Chat.Id, "لتحليل المستند ابعته بصيغة PDF أو Word (.docx). إذا عندك ملف .doc قديم احفظه بصيغة .docx.", reply, cancellationToken);
                return;
            }
            var maxBytes = StudyDocument.MaxBytes;
            if (studyFile.FileSize > maxBytes)
            {
                await SafeReply(message.Chat.Id, $"حد تحليل {(pdf ? "PDF" : "Word")} هو {maxBytes / (1024 * 1024)} ميغابايت. ابعت الجزء اللي بدك تدرسه بملف أصغر.", reply, cancellationToken);
                return;
            }
            try
            {
                var bytes = await downloadImage(studyFile.FileId, maxBytes, cancellationToken);
                var document = StudyDocument.Read(bytes, pdf);
                var question = string.IsNullOrWhiteSpace(message.Caption)
                    ? "لخّص المستند بالعربية واذكر أهم أفكاره. ثم ادعني للسؤال عن جزئية محددة." : message.Caption.Trim();
                await SafeReply(message.Chat.Id, "📄 وصلني المستند، بقرأه هسا…", reply, cancellationToken);
                var result = await geminiChat.ReplyWithDocumentAsync(userId, question, document, cancellationToken);
                await SafeReply(message.Chat.Id, result.Text, reply, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or System.Xml.XmlException)
            {
                await SafeReply(message.Chat.Id, "تعذرت قراءة المستند. جرّب PDF قابل للفتح أو DOCX فيه نص، أو ابعت الجزء المطلوب بملف أصغر.", reply, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Document analysis failed ({ExceptionType}).", exception.GetType().Name);
                await SafeReply(message.Chat.Id, "تعذّر تحليل المستند هالمرة. جرّب تبعته مرة ثانية.", reply, cancellationToken);
            }
            return;
        }
        if (imageAttachment is not null)
        {
            if (_flows.ContainsKey(userId))
            {
                await SafeReply(message.Chat.Id, "خلّينا نكمّل ربط Moodle أولاً؛ أرسل الرقم الجامعي أو كلمة المرور كنص، أو /cancel لإلغاء الربط. لن أرسل الصورة إلى المساعد أثناء إدخال بيانات الدخول.", reply, cancellationToken);
                return;
            }
            await HandleImageAsync(message, imageAttachment, downloadImage, reply, cancellationToken);
            return;
        }
        if (audioAttachment is not null)
        {
            if (_flows.ContainsKey(userId))
            {
                await SafeReply(message.Chat.Id, "خلّينا نكمّل ربط Moodle بالرسائل النصية فقط؛ أرسل الرقم أو كلمة المرور كنص، أو /cancel لإلغاء الربط.", reply, cancellationToken);
                return;
            }
            var transcript = await TranscribeVoiceAsync(message, audioAttachment, downloadImage, reply, cancellationToken);
            if (transcript is null) return;
            messageText = transcript;
            command = messageText.Split(' ', 2)[0].Split('@', 2)[0].ToLowerInvariant();
        }
        if (!_flows.ContainsKey(userId) && !command.StartsWith('/')
            && NaturalLanguageCommandRouter.MapToCommand(messageText) is { } routedCommand)
        {
            command = routedCommand;
            logger.LogInformation("Mapped an approved user's natural-language request to {Command}.", routedCommand);
        }
        if (command == "/cancel")
        {
            _flows.TryRemove(message.From.Id, out _);
            _assignmentCoursePickers.TryRemove(userId, out _);
            _examCoursePickers.TryRemove(userId, out _);
            ClearAssignmentSubmissionFlow(userId);
            await SafeReply(message.Chat.Id, "تم إلغاء العملية الحالية.", reply, cancellationToken);
            return;
        }
        if (command is "/submit_assignment" or "/submit_homework")
        {
            await SafeReply(message.Chat.Id, "⏳ جاري تحميل مساقاتك لاختيار الواجب...", reply, cancellationToken);
            var courses = await moodleBrowser.GetAssignmentCoursesAsync(userId, cancellationToken);
            if (!await authorization.IsApprovedAsync(userId, cancellationToken))
            { await SafeReply(message.Chat.Id, "تغير اعتماد حسابك أثناء الطلب؛ لم أعرض بيانات Moodle.", reply, cancellationToken); return; }
            if (courses.Kind is MoodleAssignmentsResultKind.Expired or MoodleAssignmentsResultKind.SessionRestoreFailed
                or MoodleAssignmentsResultKind.Unavailable or MoodleAssignmentsResultKind.ExtractionFailed)
            { await SafeReply(message.Chat.Id, FormatAssignmentCourseListError(courses.Kind), reply, cancellationToken); return; }
            if (courses.Courses.Count == 0) { await SafeReply(message.Chat.Id, "لم أجد مساقات مسجلة في حساب Moodle.", reply, cancellationToken); return; }
            var submissionRequest = Guid.NewGuid();
            ClearAssignmentSubmissionFlow(userId);
            _assignmentSubmissionFlows[userId] = new AssignmentSubmissionFlow(submissionRequest, AssignmentSubmissionStep.ChooseCourse,
                courses.Courses.ToDictionary(c => c.Id, c => c.Name), [], null, null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow.AddMinutes(15));
            var choices = courses.Courses.Take(100).Select(c => (TruncateButtonLabel(c.Name), $"submitcourse:{submissionRequest:N}:{c.Id}")).ToArray();
            await coursePicker(message.Chat.Id, "اختر المساق الذي يحتوي الواجب الذي تريد تسليمه:", choices, cancellationToken);
            return;
        }
        if (TryRecognizeAdminMessageRequest(messageText))
        {
            if (authorization.AdministratorId == userId)
            {
                await SafeReply(message.Chat.Id, "أنت مسؤول البوت 😄 ابعث الرسالة مباشرة للمحادثة المطلوبة.", reply, cancellationToken);
                return;
            }
            var relayRequest = Guid.NewGuid();
            _messageRelayFlows[userId] = new MessageRelayFlow(relayRequest, null, DateTimeOffset.UtcNow.AddMinutes(10));
            var choices = new (string Text, string CallbackData)[]
            {
                ("📝 رسالة نصية", $"relaytype:{relayRequest:N}:text"),
                ("📎 ملف", $"relaytype:{relayRequest:N}:file"),
                ("🎬 فيديو", $"relaytype:{relayRequest:N}:video"),
                ("🎙️ فويس", $"relaytype:{relayRequest:N}:voice"),
                ("🖼️ صورة", $"relaytype:{relayRequest:N}:photo")
            };
            await coursePicker(message.Chat.Id, "أكيد، بوصّلها للمهندس محمد 💌 شو حابب تبعت؟ اختار النوع، وبعدها أرسل المحتوى. /cancel للإلغاء.", choices, cancellationToken);
            return;
        }
        if (command == "/link" || command == "/connect_moodle")
        {
            _flows[message.From.Id] = new LinkFlow(LinkStep.StudentId, null, DateTimeOffset.UtcNow);
            await SafeReply(message.Chat.Id, "لنبدأ ربط حساب Moodle. أرسل رقمك الجامعي في الرسالة التالية. أرسل كلمة المرور فقط بعد أن يطلبها البوت، وسأحاول حذف رسالتها فوراً.", reply, cancellationToken);
            return;
        }
        if (command == "/logout")
        {
            _studyViews.TryRemove(userId, out _);
            _flows.TryRemove(message.From.Id, out _);
            ClearAssignmentSubmissionFlow(userId);
            try
            {
                await sessions.DeleteAsync(message.From.Id, cancellationToken);
                await SafeReply(message.Chat.Id, "تم فصل حساب Moodle وحذف الجلسة المخزنة.", reply, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Moodle logout failed ({ExceptionType}).", exception.GetType().Name);
                await SafeReply(message.Chat.Id, "تعذر حذف جلسة Moodle من قاعدة البيانات الآن. حاول مرة أخرى لاحقاً.", reply, cancellationToken);
            }
            return;
        }

        if (_flows.TryGetValue(message.From.Id, out var flow))
        {
            if (DateTimeOffset.UtcNow - flow.StartedAt > TimeSpan.FromMinutes(10))
            {
                _flows.TryRemove(message.From.Id, out _);
                await SafeReply(message.Chat.Id, "انتهت مهلة الربط. أرسل /link للبدء من جديد.", reply, cancellationToken);
                return;
            }

            if (flow.Step == LinkStep.StudentId)
            {
                if (messageText.Length is < 4 or > 32 || !messageText.All(char.IsLetterOrDigit))
                {
                    await SafeReply(message.Chat.Id, "رقم الطالب غير صالح. أرسله بأحرف أو أرقام فقط، أو أرسل /cancel.", reply, cancellationToken);
                    return;
                }
                _flows[message.From.Id] = flow with { Step = LinkStep.Password, StudentId = messageText };
                await SafeReply(message.Chat.Id, "تم استلام الرقم الجامعي. أرسل كلمة مرور Moodle الآن كرسالة واحدة، والبوت سيحذف الرسالة فور استلامها.", reply, cancellationToken);
                return;
            }

            _flows.TryRemove(message.From.Id, out _);
            var password = messageText;
            messageText = string.Empty;
            message.Text = null;
            var deleted = false;
            try
            {
                try { await delete(message.Chat.Id, message.MessageId, cancellationToken); deleted = true; }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Telegram could not delete the Moodle password message ({ExceptionType}).", exception.GetType().Name);
                }

                if (!deleted)
                    await SafeReply(message.Chat.Id, "لم أتمكن من حذف رسالة كلمة المرور. احذفها يدوياً من المحادثة الآن. حذف الرسالة لا يضمن إزالتها من كل أنظمة Telegram أو النسخ الاحتياطية.", reply, cancellationToken);

                var result = await moodleBrowser.LinkAsync(message.From.Id, flow.StudentId!, password, cancellationToken);
                await SafeReply(message.Chat.Id, FormatLinkResult(result), reply, cancellationToken);
            }
            finally { password = string.Empty; }
            return;
        }

        string response;
        switch (command)
        {
            case "/status":
                var status = await moodleBrowser.GetStatusAsync(message.From.Id, cancellationToken);
                if (status.Expired)
                {
                    try { await sessions.DeleteAsync(message.From.Id, cancellationToken); }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    { logger.LogWarning("Could not remove an expired Moodle session ({ExceptionType}).", exception.GetType().Name); }
                }
                response = status.Connected
                    ? "حساب Moodle مربوط والجلسة صالحة حالياً. أرسل /my_courses لعرض المساقات."
                    : status.Expired ? "انتهت جلسة Moodle. أرسل /link لإعادة الربط."
                    : status.Unavailable ? MoodleAvailabilityMessages.TemporarilyUnavailable
                    : "حساب Moodle غير مربوط. أرسل /link للبدء.";
                break;
            case "/my_courses":
            case "/courses":
                var courseResult = await moodleBrowser.GetCoursesAsync(message.From.Id, cancellationToken);
                response = FormatCourses(courseResult);
                break;
            case "/my_assignments":
            case "/assignments":
                await SafeReply(message.Chat.Id, "⏳ جاري تحميل قائمة مساقاتك من Moodle...", reply, cancellationToken);
                var courseList = await moodleBrowser.GetAssignmentCoursesAsync(userId, cancellationToken);
                if (courseList.Kind is MoodleAssignmentsResultKind.Expired or MoodleAssignmentsResultKind.SessionRestoreFailed
                    or MoodleAssignmentsResultKind.Unavailable or MoodleAssignmentsResultKind.ExtractionFailed)
                {
                    response = FormatAssignmentCourseListError(courseList.Kind);
                    break;
                }
                if (courseList.Courses.Count == 0)
                {
                    response = "لم أجد مساقات مسجلة في حساب Moodle.";
                    break;
                }
                var pickerRequestId = Guid.NewGuid();
                var picker = new AssignmentCoursePicker(pickerRequestId,
                    courseList.Courses.ToDictionary(course => course.Id, course => course.Name), DateTimeOffset.UtcNow.AddMinutes(10));
                _assignmentCoursePickers[userId] = picker;
                var prompt = courseList.Kind == MoodleAssignmentsResultKind.Partial
                    ? "اختر مساقاً لعرض واجباته. تنبيه: تعذر تحميل بعض صفحات قائمة المساقات، وقد تكون القائمة غير مكتملة."
                    : "اختر المساق الذي تريد عرض واجباته ومواعيد التسليم الخاصة به:";
                var choices = courseList.Courses.Select(course =>
                    (Text: TruncateButtonLabel(course.Name), CallbackData: $"course:{pickerRequestId:N}:{course.Id}"))
                    .ToArray();
                try { await coursePicker(message.Chat.Id, prompt, choices, cancellationToken); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _assignmentCoursePickers.TryRemove(userId, out _);
                    logger.LogWarning("Could not send Moodle course picker ({ExceptionType}).", exception.GetType().Name);
                    await SafeReply(message.Chat.Id, "تعذر عرض قائمة المساقات حالياً. حاول مرة أخرى.", reply, cancellationToken);
                }
                return;
            case "/my_exams":
                await SafeReply(message.Chat.Id, "⏳ جاري تحميل قائمة مساقاتك من Moodle...", reply, cancellationToken);
                var examCourses = await moodleBrowser.GetAssignmentCoursesAsync(userId, cancellationToken);
                if (examCourses.Kind is MoodleAssignmentsResultKind.Expired or MoodleAssignmentsResultKind.SessionRestoreFailed
                    or MoodleAssignmentsResultKind.Unavailable or MoodleAssignmentsResultKind.ExtractionFailed)
                { response = FormatAssignmentCourseListError(examCourses.Kind); break; }
                if (examCourses.Courses.Count == 0) { response = "لم أجد مساقات مسجلة في حساب Moodle."; break; }
                var examRequestId = Guid.NewGuid();
                _examCoursePickers[userId] = new AssignmentCoursePicker(examRequestId,
                    examCourses.Courses.ToDictionary(course => course.Id, course => course.Name), DateTimeOffset.UtcNow.AddMinutes(10));
                var examPrompt = examCourses.Kind == MoodleAssignmentsResultKind.Partial
                    ? "اختر مساقاً لعرض اختباراته. قد تكون قائمة المساقات غير مكتملة."
                    : "اختر المساق الذي تريد عرض اختباراته وامتحاناته:";
                var examChoices = examCourses.Courses.Select(course =>
                    (Text: TruncateButtonLabel(course.Name), CallbackData: $"examcourse:{examRequestId:N}:{course.Id}")).ToArray();
                try { await coursePicker(message.Chat.Id, examPrompt, examChoices, cancellationToken); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _examCoursePickers.TryRemove(userId, out _);
                    logger.LogWarning("Could not send Moodle exam course picker ({ExceptionType}).", exception.GetType().Name);
                    await SafeReply(message.Chat.Id, "تعذر عرض قائمة المساقات حالياً. حاول مرة أخرى.", reply, cancellationToken);
                }
                return;
            case "/all_exams":
                await SafeReply(message.Chat.Id, "⏳ جاري جلب الاختبارات من جميع مساقاتك في Moodle...", reply, cancellationToken);
                var allExams = await moodleBrowser.GetQuizzesAsync(userId, null, cancellationToken);
                if (await authorization.IsApprovedAsync(userId, cancellationToken))
                    await ShowStudyViewAsync(userId, message.Chat.Id, null, allExams, reply, coursePicker, cancellationToken);
                return;
            case "/my_week":
                await SafeReply(message.Chat.Id, "⏳ جاري جلب الواجبات والاختبارات من جميع مساقاتك...", reply, cancellationToken);
                var weekAssignments = await moodleBrowser.GetAssignmentsAsync(userId, cancellationToken);
                var weekExams = await moodleBrowser.GetQuizzesAsync(userId, null, cancellationToken);
                response = MoodleStudyPlanner.FormatWeek(weekAssignments, weekExams, DateTimeOffset.UtcNow, moodleOptions.Value.TimeZoneId);
                break;
            case "/reset_chat":
                await geminiChat.ResetAsync(userId, cancellationToken);
                response = "تم مسح سياق المحادثة مع المساعد الذكي.";
                break;
            case "/start":
                response = "أهلاً بك في وشوشني. أرسل /link لربط حساب Moodle، أو /help لعرض الأوامر.";
                break;
            case "/help":
                response = "الأوامر المتاحة:\n/link — ربط حساب Moodle\n/status — حالة الربط\n/my_courses — مساقاتي الفعلية\n/my_assignments — اختر مساقاً لعرض واجباته ومواعيده\n/submit_assignment — اختيار واجب ورفعه بعد تأكيدك\n/my_exams — اختر مساقاً لعرض اختباراته\n/all_exams — عرض اختبارات جميع المساقات\n/my_week — المطلوب خلال السبعة أيام القادمة\n/reset_chat — مسح سياق المحادثة مع المساعد\n/logout — فصل الحساب وحذف الجلسة\n/cancel — إلغاء العملية الحالية\n\nاكتب سؤالك مباشرة للمساعد. لا ترسل كلمات مرور أو بيانات حساسة؛ تُرسل الرسائل إلى خدمة المساعد.";
                break;
            case "/upcoming": response = "أرسل /link أولاً؛ استرجاع المواعيد غير متاح بعد."; break;
            case "/latest": response = "أرسل /link أولاً؛ لا توجد مزامنة للمستجدات بعد."; break;
            case "/scan": response = "المزامنة غير متاحة في هذه المرحلة."; break;
            case "/my_quizzes":
            case "/quizzes": response = "استخدم /my_exams لاختيار مساق أو /all_exams لعرض اختبارات جميع المساقات."; break;
            case "/updates": response = "مزامنة مستجدات المساقات غير متاحة بعد."; break;
            case "/report": response = "التقارير ستتوفر في مرحلة لاحقة."; break;
            case var _ when messageText.StartsWith('/'): response = "لم أتعرف على هذا الأمر. أرسل /help."; break;
            default:
                var thinkingMessage = messageText.Any(character => character is >= '\u0600' and <= '\u06FF')
                    ? "🤔 لحظة بفكر..." : "🤔 One sec, thinking...";
                await SafeReply(message.Chat.Id, thinkingMessage, reply, cancellationToken);
                var geminiReply = await geminiChat.ReplyAsync(userId, messageText, cancellationToken);
                response = geminiReply.Text;
                break;
        }
        if (!await authorization.IsApprovedAsync(userId, cancellationToken))
        {
            _flows.TryRemove(userId, out _);
            await SafeReply(message.Chat.Id, "تم تغيير صلاحية حسابك أثناء تنفيذ الطلب؛ لم أرسل نتائج Moodle. تواصل مع مسؤول البوت.", reply, cancellationToken);
            return;
        }
        await SafeReply(message.Chat.Id, response, reply, cancellationToken);
    }

    private async Task HandleImageAsync(Message message, ImageAttachment attachment,
        Func<string, long, CancellationToken, Task<byte[]>> downloadImage,
        Func<long, string, CancellationToken, Task> reply, CancellationToken cancellationToken)
    {
        if (!IsSupportedImageMimeType(attachment.MimeType))
        {
            await SafeReply(message.Chat.Id, "أقدر أحلل صور JPEG أو PNG أو WebP أو HEIC/HEIF فقط حالياً.", reply, cancellationToken);
            return;
        }
        if (attachment.FileSize is > MaxImageBytes)
        {
            await SafeReply(message.Chat.Id, "حجم الصورة كبير 😅 أرسل صورة أصغر من 10 ميغابايت.", reply, cancellationToken);
            return;
        }

        var imageBytes = Array.Empty<byte>();
        try
        {
            imageBytes = await downloadImage(attachment.FileId, MaxImageBytes, cancellationToken);
            if (imageBytes.Length == 0)
            {
                await SafeReply(message.Chat.Id, "ما وصلني محتوى الصورة بشكل سليم. جرّب ترسلها مرة ثانية.", reply, cancellationToken);
                return;
            }
            if (imageBytes.LongLength > MaxImageBytes)
            {
                await SafeReply(message.Chat.Id, "حجم الصورة كبير 😅 أرسل صورة أصغر من 10 ميغابايت.", reply, cancellationToken);
                return;
            }

            await SafeReply(message.Chat.Id, "🤔 وصلت الصورة، خليني أشوفها...", reply, cancellationToken);
            var prompt = string.IsNullOrWhiteSpace(message.Caption)
                ? "حلل هذه الصورة واشرح محتواها بإيجاز، واذكر النصوص أو التفاصيل المهمة الظاهرة فيها. أجب بالعربية إلا إذا كان سياق المحادثة يوضح لغة أخرى."
                : message.Caption.Trim();
            if (prompt.Length > 6000)
            {
                await SafeReply(message.Chat.Id, "تعليق الصورة طويل جداً. أعد إرسالها بتعليق أقصر.", reply, cancellationToken);
                return;
            }
            var result = await geminiChat.ReplyWithImageAsync(message.From!.Id, prompt, imageBytes, attachment.MimeType, cancellationToken);
            await SafeReply(message.Chat.Id, result.Text, reply, cancellationToken);
        }
        catch (InvalidDataException)
        {
            await SafeReply(message.Chat.Id, "حجم الصورة كبير 😅 أرسل صورة أصغر من 10 ميغابايت.", reply, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Telegram image analysis failed ({ExceptionType}); image content and identifiers omitted.", exception.GetType().Name);
            await SafeReply(message.Chat.Id, "تعذر استلام الصورة أو تحليلها حالياً. جرّب صورة أصغر أو أعد المحاولة بعد قليل.", reply, cancellationToken);
        }
        finally
        {
            if (imageBytes.Length > 0) CryptographicOperations.ZeroMemory(imageBytes);
        }
    }

    private static ImageAttachment? GetImageAttachment(Message message)
    {
        if (message.Photo is { Length: > 0 } photos)
        {
            var largest = photos[^1];
            return new ImageAttachment(largest.FileId, "image/jpeg", largest.FileSize);
        }
        if (message.Document is { MimeType: { } mimeType } document && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return new ImageAttachment(document.FileId, mimeType.ToLowerInvariant(), document.FileSize);
        return null;
    }

    private async Task<string?> TranscribeVoiceAsync(Message message, AudioAttachment attachment,
        Func<string, long, CancellationToken, Task<byte[]>> downloadFile,
        Func<long, string, CancellationToken, Task> reply, CancellationToken cancellationToken)
    {
        if (!IsSupportedAudioMimeType(attachment.MimeType))
        {
            await SafeReply(message.Chat!.Id, "صيغة هالصوت مش مدعومة حالياً. ابعت Voice من Telegram أو ملفاً بصيغة OGG/Opus أو MP3 أو WAV أو M4A.", reply, cancellationToken);
            return null;
        }
        if (attachment.FileSize is > MaxAudioBytes)
        {
            await SafeReply(message.Chat!.Id, "الصوت طويل/كبير عليّ شوي 😅 ابعت تسجيلاً أصغر من 10 ميغابايت.", reply, cancellationToken);
            return null;
        }

        var audioBytes = Array.Empty<byte>();
        try
        {
            audioBytes = await downloadFile(attachment.FileId, MaxAudioBytes, cancellationToken);
            if (audioBytes.Length == 0)
            {
                await SafeReply(message.Chat!.Id, "ما وصلني محتوى الصوت بشكل سليم. جرّب تبعته مرة ثانية.", reply, cancellationToken);
                return null;
            }
            if (audioBytes.LongLength > MaxAudioBytes)
            {
                await SafeReply(message.Chat!.Id, "الصوت طويل/كبير عليّ شوي 😅 ابعت تسجيلاً أصغر من 10 ميغابايت.", reply, cancellationToken);
                return null;
            }

            await SafeReply(message.Chat!.Id, "🎧 وصلتني، خليني أسمعك...", reply, cancellationToken);
            var result = await geminiChat.TranscribeAudioAsync(message.From!.Id, audioBytes, attachment.MimeType, cancellationToken);
            if (result.Kind != GeminiReplyKind.Success || string.IsNullOrWhiteSpace(result.Text))
            {
                await SafeReply(message.Chat!.Id, result.Text, reply, cancellationToken);
                return null;
            }
            return result.Text.Trim();
        }
        catch (InvalidDataException)
        {
            await SafeReply(message.Chat!.Id, "الصوت كبير 😅 ابعت تسجيلاً أصغر من 10 ميغابايت.", reply, cancellationToken);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Telegram voice transcription failed ({ExceptionType}); audio content and identifiers omitted.", exception.GetType().Name);
            await SafeReply(message.Chat!.Id, "تعذر استلام الصوت أو فهمه حالياً. جرّب تبعته مرة ثانية بعد قليل.", reply, cancellationToken);
            return null;
        }
        finally
        {
            if (audioBytes.Length > 0) CryptographicOperations.ZeroMemory(audioBytes);
        }
    }

    private static AudioAttachment? GetAudioAttachment(Message message)
    {
        if (message.Voice is { } voice)
            return new AudioAttachment(voice.FileId, NormalizeAudioMimeType(voice.MimeType, "audio/ogg"), voice.FileSize);
        if (message.Audio is { } audio)
            return new AudioAttachment(audio.FileId, NormalizeAudioMimeType(audio.MimeType, "audio/mpeg"), audio.FileSize);
        if (message.Document is { MimeType: { } mimeType } document && mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            return new AudioAttachment(document.FileId, NormalizeAudioMimeType(mimeType, "audio/ogg"), document.FileSize);
        return null;
    }

    private static string NormalizeAudioMimeType(string? mimeType, string fallback) =>
        string.IsNullOrWhiteSpace(mimeType) ? fallback : mimeType.Split(';', 2)[0].Trim().ToLowerInvariant();

    private static bool IsSupportedAudioMimeType(string mimeType) => mimeType is
        "audio/ogg" or "audio/opus" or "audio/mpeg" or "audio/mp3" or "audio/wav" or "audio/aac" or "audio/aiff" or "audio/flac" or "audio/m4a" or "audio/webm";

    private static bool IsSupportedImageMimeType(string mimeType) => mimeType is
        "image/jpeg" or "image/png" or "image/webp" or "image/heic" or "image/heif";

    public async Task HandleCallbackAsync(
        CallbackQuery callback,
        Func<long, string, CancellationToken, Task> reply,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> coursePicker,
        Func<long, Stream, string, CancellationToken, Task> sendDocument,
        CancellationToken cancellationToken,
        Func<long, Message, CancellationToken, Task>? relayMessageToUser = null)
    {
        var answered = false;
        try
        {
            if (callback.From is null)
            {
                await answer(callback.Id, "تعذر التحقق من هوية المرسل.", cancellationToken);
                answered = true;
                return;
            }
            if (await authorization.IsBlockedAsync(callback.From.Id, cancellationToken))
            {
                if (callback.Message?.Chat.Type == ChatType.Private)
                    await reply(callback.Message.Chat.Id, "تم تعليق إمكانية استخدامك للبوت. تواصل مع مسؤول وشوشني إذا كنت تعتقد أن هذا خطأ.", cancellationToken);
                await answer(callback.Id, "تم تعليق إمكانية استخدامك للبوت.", cancellationToken);
                answered = true;
                return;
            }
            try { await users.RecordActivityAsync(callback.From.Id, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { logger.LogDebug("Could not update dashboard last-activity time ({ExceptionType}).", exception.GetType().Name); }
            if (callback.Message is null || callback.Data is null)
            {
                await answer(callback.Id, "تعذر قراءة طلب المراجعة.", cancellationToken);
                answered = true;
                return;
            }
            if (callback.Data.StartsWith("study:", StringComparison.Ordinal))
            {
                await HandleStudyFilterAsync(callback, reply, answer, () => answered = true, cancellationToken);
                return;
            }
            if (callback.Data.StartsWith("course:", StringComparison.Ordinal))
            {
                await HandleAssignmentCourseCallbackAsync(callback, reply, answer, edit, coursePicker, cancellationToken, () => answered = true);
                return;
            }
            if (callback.Data.StartsWith("examcourse:", StringComparison.Ordinal))
            {
                await HandleExamCourseCallbackAsync(callback, reply, answer, edit, coursePicker, cancellationToken, () => answered = true);
                return;
            }
            if (callback.Data.StartsWith("submit", StringComparison.Ordinal))
            {
                await HandleAssignmentSubmissionCallbackAsync(callback, reply, answer, edit, coursePicker, sendDocument, cancellationToken, () => answered = true);
                return;
            }
            if (callback.Data.StartsWith("relaytype:", StringComparison.Ordinal))
            {
                await HandleRelayTypeCallbackAsync(callback, answer, edit, cancellationToken, () => answered = true);
                return;
            }
            if (callback.Data.StartsWith("relayagain:", StringComparison.Ordinal)
                || callback.Data.StartsWith("relayfinish:", StringComparison.Ordinal))
            {
                await HandleRelayControlCallbackAsync(callback, answer, edit, coursePicker, cancellationToken, () => answered = true);
                return;
            }
            if (!await authorization.IsAdminAsync(callback.From.Id, cancellationToken))
            {
                await answer(callback.Id, "هذا الإجراء مخصص لمسؤول البوت.", cancellationToken);
                answered = true;
                return;
            }
            if (callback.Data is "deploy-provider:vercel" or "deploy-provider:render")
            {
                if (callback.Message.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From.Id)
                    return;
                var provider = callback.Data == "deploy-provider:vercel" ? DeploymentProvider.Vercel : DeploymentProvider.Render;
                await answer(callback.Id, "جارٍ عرض المشاريع", cancellationToken);
                answered = true;
                await HandleProjectDeploymentAsync(new(provider, ""), callback.Message, reply, coursePicker, cancellationToken);
                return;
            }
            if (callback.Data.StartsWith("deploy-project:", StringComparison.Ordinal))
            {
                await HandleDeploymentPickerAsync(callback, reply, answer, coursePicker, cancellationToken);
                answered = true;
                return;
            }
            var parts = callback.Data.Split(':', 3);
            if (parts.Length == 3 && parts[0] == "legacyreply")
            {
                var adminId = callback.From.Id;
                if (relayMessageToUser is null || callback.Message.Chat.Type != ChatType.Private || callback.Message.Chat.Id != adminId
                    || !Guid.TryParseExact(parts[2], "N", out var confirmationId)
                    || !_legacyReplies.TryGetValue(adminId, out var pending) || pending.Id != confirmationId
                    || (parts[1] != "send" && parts[1] != "cancel")
                    || !_legacyReplies.TryRemove(new KeyValuePair<long, LegacyReplyConfirmation>(adminId, pending))
                    || pending.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    await answer(callback.Id, "انتهت مهلة التأكيد. اعمل Reply من جديد.", cancellationToken);
                    answered = true;
                    return;
                }
                await answer(callback.Id, parts[1] == "send" ? "جارٍ إرسال الرد..." : "تم الإلغاء.", cancellationToken);
                answered = true;
                if (parts[1] == "cancel") return;
                if (!await authorization.IsApprovedAsync(pending.SenderId, cancellationToken))
                {
                    await SafeReply(adminId, "المستلم لم يعد معتمداً.", reply, cancellationToken);
                    return;
                }
                if (!await TrackRelayedMessageAsync(pending.BotId, adminId, pending.SenderId, pending.RelayMessageId, cancellationToken))
                {
                    await SafeReply(adminId, "تعذر تثبيت المستلم لهاي الرسالة، لذلك ما أرسلت الرد.", reply, cancellationToken);
                    return;
                }
                await DeliverAdminReplyAsync(adminId, new RelayedMessageRecipient(adminId, pending.SenderId, DateTimeOffset.MaxValue),
                    pending.Reply, relayMessageToUser, reply, cancellationToken);
                return;
            }
            if (parts.Length != 3 || parts[0] != "reg" || !Guid.TryParse(parts[2], out var requestId) ||
                (parts[1] != "approve" && parts[1] != "reject"))
            {
                await answer(callback.Id, "بيانات الطلب غير صالحة.", cancellationToken);
                answered = true;
                return;
            }
            var target = parts[1] == "approve" ? TelegramRegistrationStatus.Approved : TelegramRegistrationStatus.Rejected;
            var registration = await users.TransitionPendingAsync(requestId, target, callback.From.Id, cancellationToken);
            if (registration is null)
            {
                await answer(callback.Id, "الطلب غير موجود أو سبق اتخاذ قرار بشأنه.", cancellationToken);
                answered = true;
                var existing = await users.GetByRequestIdAsync(requestId, cancellationToken);
                if (existing is not null)
                    await edit(callback.Message.Chat.Id, callback.Message.MessageId,
                        $"تمت معالجة الطلب مسبقاً: {StatusArabic(existing.Status)}.", cancellationToken);
                return;
            }
            await answer(callback.Id, target == TelegramRegistrationStatus.Approved ? "تم قبول الطلب." : "تم رفض الطلب.", cancellationToken);
            answered = true;
            await NotifyApplicantAsync(registration, reply, cancellationToken);
            await edit(callback.Message.Chat.Id, callback.Message.MessageId,
                target == TelegramRegistrationStatus.Approved ? "تم قبول الطلب ✅" : "تم رفض الطلب ❌", cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Registration callback failed ({ExceptionType}).", exception.GetType().Name);
            if (!answered)
            {
                try { await answer(callback.Id, "تعذر معالجة الطلب حالياً.", cancellationToken); }
                catch (Exception answerException) when (answerException is not OperationCanceledException)
                { logger.LogDebug("Could not acknowledge registration callback ({ExceptionType}).", answerException.GetType().Name); }
            }
        }
    }

    private async Task HandleRelayTypeCallbackAsync(CallbackQuery callback,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        CancellationToken cancellationToken, Action markAnswered)
    {
        if (callback.Message!.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From!.Id)
        { await answer(callback.Id, "اختيار نوع الرسالة متاح في محادثتك الخاصة مع وشوشني.", cancellationToken); markAnswered(); return; }
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        { await answer(callback.Id, "حسابك غير معتمد لاستخدام وشوشني.", cancellationToken); markAnswered(); return; }

        var parts = callback.Data!.Split(':');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var requestId)
            || !Enum.TryParse<MessageRelayContentType>(parts[2], true, out var contentType)
            || !Enum.IsDefined(typeof(MessageRelayContentType), contentType))
        {
            await answer(callback.Id, "اختيار غير صالح. اطلب إيصال الرسالة من جديد.", cancellationToken); markAnswered(); return;
        }
        if (!_messageRelayFlows.TryGetValue(callback.From.Id, out var flow) || flow.RequestId != requestId)
        {
            await answer(callback.Id, "انتهت صلاحية الاختيار. اطلب إيصال الرسالة من جديد.", cancellationToken); markAnswered();
            await edit(callback.Message.Chat.Id, callback.Message.MessageId, "انتهت صلاحية هذه القائمة. اطلب إيصال رسالة من جديد.", cancellationToken);
            return;
        }
        if (flow.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _messageRelayFlows.TryRemove(callback.From.Id, out _);
            await answer(callback.Id, "انتهت مهلة الإرسال.", cancellationToken); markAnswered();
            await edit(callback.Message.Chat.Id, callback.Message.MessageId, "انتهت مهلة الإرسال. اطلب إيصال رسالة من جديد.", cancellationToken);
            return;
        }

        var updated = flow with { ContentType = contentType, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
        _messageRelayFlows[callback.From.Id] = updated;
        await answer(callback.Id, $"تم اختيار {RelayContentTypeArabic(contentType)}.", cancellationToken); markAnswered();
        await edit(callback.Message.Chat.Id, callback.Message.MessageId,
            $"تم اختيار: {RelayContentTypeArabic(contentType)} ✅\n{RelayContentPrompt(contentType)}\n\nللإلغاء أرسل /cancel.", cancellationToken);
    }

    private async Task HandleRelayControlCallbackAsync(CallbackQuery callback,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken, Action markAnswered)
    {
        if (callback.Message!.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From!.Id)
        { await answer(callback.Id, "هذا الخيار متاح في محادثتك الخاصة مع وشوشني.", cancellationToken); markAnswered(); return; }
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        { await answer(callback.Id, "حسابك غير معتمد لاستخدام وشوشني.", cancellationToken); markAnswered(); return; }

        var parts = callback.Data!.Split(':');
        if (parts.Length != 2 || !Guid.TryParseExact(parts[1], "N", out var requestId)
            || !_messageRelayFlows.TryGetValue(callback.From.Id, out var flow)
            || flow.RequestId != requestId || flow.ContentType is not null)
        {
            await answer(callback.Id, "انتهت صلاحية هذا الخيار. ابدأ طلباً جديداً إذا أردت.", cancellationToken); markAnswered(); return;
        }
        if (flow.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _messageRelayFlows.TryRemove(callback.From.Id, out _);
            await answer(callback.Id, "انتهت مهلة الإرسال.", cancellationToken); markAnswered();
            await edit(callback.Message.Chat.Id, callback.Message.MessageId, "انتهت مهلة الإرسال.", cancellationToken);
            return;
        }

        if (parts[0] == "relayfinish")
        {
            _messageRelayFlows.TryRemove(callback.From.Id, out _);
            await answer(callback.Id, "تم إنهاء الإرسال.", cancellationToken); markAnswered();
            await edit(callback.Message.Chat.Id, callback.Message.MessageId, "تم إنهاء إرسال الرسائل للمهندس محمد. إذا احتجت ترسل لاحقاً، اطلب ذلك مني بأي وقت.", cancellationToken);
            return;
        }
        if (parts[0] != "relayagain")
        { await answer(callback.Id, "خيار غير صالح.", cancellationToken); markAnswered(); return; }

        var nextRequest = Guid.NewGuid();
        _messageRelayFlows[callback.From.Id] = new MessageRelayFlow(nextRequest, null, DateTimeOffset.UtcNow.AddMinutes(10));
        await answer(callback.Id, "تمام، شو نوع الرسالة الجديدة؟", cancellationToken); markAnswered();
        await edit(callback.Message.Chat.Id, callback.Message.MessageId, "بدأنا رسالة جديدة.", cancellationToken);
        var choices = new (string Text, string CallbackData)[]
        {
            ("📝 رسالة نصية", $"relaytype:{nextRequest:N}:text"),
            ("📎 ملف", $"relaytype:{nextRequest:N}:file"),
            ("🎬 فيديو", $"relaytype:{nextRequest:N}:video"),
            ("🎙️ فويس", $"relaytype:{nextRequest:N}:voice"),
            ("🖼️ صورة", $"relaytype:{nextRequest:N}:photo")
        };
        await picker(callback.Message.Chat.Id, "اختار نوع الرسالة الجديدة التي تريد إيصالها:", choices, cancellationToken);
    }

    private async Task HandleProjectDeploymentAsync(ProjectDeploymentCommand command, Message message,
        Func<long, string, CancellationToken, Task> reply,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> coursePicker,
        CancellationToken token)
    {
        const string help = "اعرض المشاريع بـ /deploy_projects render أو /deploy_projects vercel. لإعادة النشر اكتب /redeploy vercel اسم-المشروع أو استخدم render.";
        var chatId = message.Chat.Id;
        if (command.Provider is not { } provider)
        {
            await coursePicker(chatId, "على أي منصة بدك تعيد النشر؟",
                [("Vercel", "deploy-provider:vercel"), ("Render", "deploy-provider:render")], token);
            return;
        }

        try
        {
            if (provider == DeploymentProvider.GitHub)
            {
                var repositories = await deployments.ListGitHubRepositoriesAsync(token);
                var result = repositories.Count > 0 ? "مستودعات GitHub المتاحة\n• " + string.Join("\n• ", repositories)
                    : "ما ظهر أي مستودع للحساب ضمن صلاحيات المفتاح.";
                await SafeReply(chatId, result, reply, token);
                return;
            }

            var projects = await deployments.ListProjectsAsync(provider, token);
            if (command.Project == "" && projects.Count > 0)
            {
                var picker = new DeploymentPicker(Guid.NewGuid(), provider,
                    projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase).ThenBy(project => project.Scope).ToArray(),
                    DateTimeOffset.UtcNow.AddMinutes(10));
                _deploymentPickers[chatId] = picker;
                await ShowDeploymentProjectsAsync(chatId, picker, 0, coursePicker, token);
                return;
            }
            if (string.IsNullOrEmpty(command.Project))
            {
                var heading = command.Project == null ? $"المشاريع المتاحة على {provider}" : $"أي مشروع بدك تعيد نشره على {provider}؟";
                var result = projects.Count > 0 ? heading + "\n" +
                    string.Join("\n", projects.Select(project => project.Name).Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Select(name => $"• {name}"))
                    : $"ما ظهر أي مشروع متاح على {provider}.";
                await SafeReply(chatId, result, reply, token);
                return;
            }

            var selection = command.Project.Split(" @", 2, StringSplitOptions.TrimEntries);
            var matches = projects.Where(project =>
                (string.Equals(project.Name, selection[0], StringComparison.OrdinalIgnoreCase)
                    || string.Equals(project.Id, selection[0], StringComparison.OrdinalIgnoreCase))
                && (selection.Length == 1 || string.Equals(project.Scope, selection[1], StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches.Length > 1 && matches.Select(project => project.Scope).Distinct().Count() > 1)
            {
                var choices = matches.OrderBy(project => project.Scope)
                    .Select(project => $"• {project.Scope}\n/redeploy {provider.ToString().ToLowerInvariant()} {project.Name} @{project.Scope}");
                await SafeReply(chatId, $"في أكثر من مشروع اسمه «{selection[0]}». أي حساب أو فريق بتقصد؟\n\n"
                    + string.Join("\n\n", choices), reply, token);
                return;
            }
            if (matches.Length != 1)
            {
                var result = matches.Length == 0 ? $"ما لقيت مشروع بالاسم «{command.Project}» على {provider}."
                    : "في أكثر من خدمة بنفس الاسم على Render. اختار الخدمة من لوحة Render حتى تتأكد من الهدف.";
                await SafeReply(chatId, result + "\n" + help, reply, token);
                return;
            }

            // Telegram can redeliver a message. Never repeat a deployment POST for the same update in this process.
            lock (_deploymentMessages)
            {
                if (_deploymentMessages.Contains(message.MessageId)) return;
                if (_deploymentMessages.Count >= 256) _deploymentMessages.Remove(_deploymentMessages.Min());
                _deploymentMessages.Add(message.MessageId);
            }
            var project = matches[0];
            var deploy = await deployments.RedeployAsync(provider, project, token);
            await SendDeploymentReceiptAsync(chatId, provider, project, deploy, reply, token);
        }
        catch (DeploymentCommandException exception)
        {
            await SafeReply(chatId, exception.Message, reply, token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Project deployment command failed on {Provider} ({ExceptionType}).", provider, exception.GetType().Name);
            await SafeReply(chatId, $"تعذّر التحقق من نتيجة الطلب على {provider}. راجع لوحة المنصة قبل إعادة الطلب.", reply, token);
        }
    }

    private sealed record DeploymentPicker(Guid Id, DeploymentProvider Provider, DeploymentProject[] Projects,
        DateTimeOffset ExpiresAt, int? SelectedIndex = null);

    private const int DeploymentPageSize = 20;

    private static async Task ShowDeploymentProjectsAsync(long chatId, DeploymentPicker picker, int offset,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> show, CancellationToken token)
    {
        var duplicateNames = picker.Projects.GroupBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = picker.Projects.Skip(offset).Take(DeploymentPageSize).Select((project, index) =>
            (TruncateButtonLabel(duplicateNames.Contains(project.Name) ? $"{project.Name} ({project.Scope})" : project.Name),
                $"deploy-project:pick:{picker.Id:N}:{offset + index}")).ToList();
        if (offset > 0)
            choices.Add(("السابق", $"deploy-project:page:{picker.Id:N}:{offset - DeploymentPageSize}"));
        if (offset + DeploymentPageSize < picker.Projects.Length)
            choices.Add(("التالي", $"deploy-project:page:{picker.Id:N}:{offset + DeploymentPageSize}"));
        choices.Add(("إلغاء", $"deploy-project:cancel:{picker.Id:N}:0"));
        await show(chatId, $"أي مشروع بدك تعيد نشره على {picker.Provider}؟", choices, token);
    }

    private async Task HandleDeploymentPickerAsync(CallbackQuery callback,
        Func<long, string, CancellationToken, Task> reply, Func<string, string, CancellationToken, Task> answer,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> show, CancellationToken token)
    {
        var chatId = callback.From.Id;
        var parts = callback.Data!.Split(':');
        if (callback.Message?.Chat.Type != ChatType.Private || callback.Message.Chat.Id != chatId
            || parts.Length != 4 || !Guid.TryParseExact(parts[2], "N", out var id)
            || !_deploymentPickers.TryGetValue(chatId, out var picker) || picker.Id != id
            || picker.ExpiresAt <= DateTimeOffset.UtcNow || !int.TryParse(parts[3], out var index)
            || index < 0 || index >= picker.Projects.Length)
        {
            await answer(callback.Id, "انتهت صلاحية الاختيار. اطلب عرض المشاريع من جديد.", token);
            return;
        }

        switch (parts[1])
        {
            case "page" when picker.SelectedIndex == null && index % DeploymentPageSize == 0:
                await answer(callback.Id, "جارٍ عرض المشاريع", token);
                await ShowDeploymentProjectsAsync(chatId, picker, index, show, token);
                return;
            case "pick" when picker.SelectedIndex == null:
                var selected = picker with { Id = Guid.NewGuid(), SelectedIndex = index };
                if (_deploymentPickers.TryUpdate(chatId, selected, picker))
                {
                    var project = picker.Projects[index];
                    await answer(callback.Id, "تم اختيار المشروع", token);
                    await show(chatId, $"تأكد إنك بدك تعيد نشر «{project.Name}» على {picker.Provider} (الحساب {project.Scope})؟",
                        [("تأكيد الديبلوي", $"deploy-project:confirm:{selected.Id:N}:{index}"),
                         ("إلغاء", $"deploy-project:cancel:{selected.Id:N}:{index}")], token);
                    return;
                }
                break;
            case "cancel":
                if (_deploymentPickers.TryRemove(new KeyValuePair<long, DeploymentPicker>(chatId, picker)))
                {
                    await answer(callback.Id, "تم إلغاء الديبلوي", token);
                    return;
                }
                break;
            case "confirm" when picker.SelectedIndex == index:
                if (_deploymentPickers.TryRemove(new KeyValuePair<long, DeploymentPicker>(chatId, picker)))
                {
                    await answer(callback.Id, "جارٍ إرسال طلب الديبلوي", token);
                    var project = picker.Projects[index];
                    try
                    {
                        var deploy = await deployments.RedeployAsync(picker.Provider, project, token);
                        await SendDeploymentReceiptAsync(chatId, picker.Provider, project, deploy, reply, token);
                    }
                    catch (DeploymentCommandException exception)
                    {
                        await SafeReply(chatId, exception.Message, reply, token);
                    }
                    catch (Exception exception) when (!token.IsCancellationRequested)
                    {
                        logger.LogWarning("Project deployment confirmation failed on {Provider} ({ExceptionType}).", picker.Provider, exception.GetType().Name);
                        await SafeReply(chatId, $"تعذّر التحقق من نتيجة الطلب على {picker.Provider}. راجع لوحة المنصة قبل إعادة الطلب.", reply, token);
                    }
                    return;
                }
                break;
        }
        await answer(callback.Id, "تم استخدام هذا الاختيار أو انتهت صلاحيته.", token);
    }

    private Task SendDeploymentReceiptAsync(long chatId, DeploymentProvider provider, DeploymentProject project, DeploymentReceipt deploy,
        Func<long, string, CancellationToken, Task> reply, CancellationToken token) =>
        SafeReply(chatId, $"✅ {provider} استلم طلب إعادة نشر «{project.Name}».\nمعرّف النشر {deploy.Id}"
            + (deploy.Status == null ? "" : $"\nالحالة الحالية {deploy.Status}"), reply, token);

    private async Task<bool> HandleAdminCommandAsync(string command, string messageText, long adminId, long chatId,
        Func<long, string, CancellationToken, Task> reply,
        Func<long, string, Guid, CancellationToken, Task> adminRequest,
        CancellationToken cancellationToken)
    {
        var pieces = messageText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        switch (command)
        {
            case "/start":
                await SafeReply(chatId, "أهلاً بك في وشوشني.\n/help لعرض الأوامر\n/admin لفتح لوحة الإدارة\n/pending_users لطلبات الانضمام\n/users لإحصاءات المستخدمين\n/approve <id> أو /reject <id> للطلبات، و/revoke <id> لسحب اعتماد مستخدم معتمد.", reply, cancellationToken);
                return true;
            case "/admin":
                await SafeReply(chatId, "لوحة إدارة وشوشني: https://wawshnibot.onrender.com/admin\nسجّل الدخول باسم المستخدم وكلمة المرور اللذين أعددتهما في إعدادات Render.", reply, cancellationToken);
                return true;
            case "/help":
                await SafeReply(chatId, "أوامر المسؤول:\n/start — ترحيب\n/admin — فتح لوحة الإدارة\n/deploy_projects render|vercel — عرض المشاريع\n/redeploy render|vercel <project> — إعادة نشر مشروع\n/github_repos — مستودعات GitHub\n/link — ربط Moodle\n/status — حالة الربط\n/my_courses — المساقات\n/my_assignments — اختيار مساق لعرض الواجبات\n/my_exams — اختيار مساق لعرض الاختبارات\n/all_exams — عرض اختبارات جميع المساقات\n/my_week — المطلوب خلال السبعة أيام القادمة\n/reset_chat — مسح سياق المحادثة مع المساعد\n/logout — فصل Moodle\n/pending_users — الطلبات المعلقة\n/users — إحصاءات المستخدمين\n/approve <telegram_user_id> — قبول طلب معلق أو إعادة اعتماد مرفوض\n/reject <telegram_user_id> — رفض طلب معلق فقط\n/revoke <telegram_user_id> — سحب اعتماد مستخدم معتمد\n/reply <telegram_user_id> — ثم أرسل الرد، أو أضف نص الرد بعد المعرّف\n\nللرد السريع، اضغط Reply على رسالة المرسل المنسوخة، أو قل «بدي أرد على الرسالة» ثم أرسل الرد.\nتقدر كمان تطلب مهام Moodle بطريقتك، مثل «بدي أربط Moodle»، «ورجيني واجباتي»، أو «شو امتحاناتي؟». " + ImageAnalysisHelp + " لا ترسل كلمات مرور أو بيانات حساسة؛ تُرسل الرسائل العادية إلى خدمة المساعد. ", reply, cancellationToken);
                return true;
            case "/pending_users":
                var pending = await users.GetPendingAsync(cancellationToken);
                if (pending.Count == 0) { await SafeReply(chatId, "لا توجد طلبات انضمام معلّقة حالياً.", reply, cancellationToken); return true; }
                foreach (var registration in pending)
                {
                    var name = string.Join(" ", new[] { registration.FirstName, registration.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (string.IsNullOrWhiteSpace(name)) name = "غير متاح";
                    var username = string.IsNullOrWhiteSpace(registration.Username) ? "غير متاح" : "@" + registration.Username;
                    await adminRequest(chatId, $"🔔 طلب انضمام معلّق\n👤 {name}\n🔹 Username: {username}\n🆔 {registration.TelegramUserId}\n📅 {registration.RegisteredAt:yyyy-MM-dd HH:mm} UTC", registration.RequestId, cancellationToken);
                }
                return true;
            case "/users":
                var counts = await users.GetCountsAsync(cancellationToken);
                await SafeReply(chatId, $"إحصاءات المستخدمين:\nالإجمالي: {counts.Total}\nالمعتمدون: {counts.Approved}\nقيد المراجعة: {counts.Pending}\nالمرفوضون/المسحوب اعتمادهم: {counts.Rejected}", reply, cancellationToken);
                return true;
            case "/reply":
                var recipientIdText = pieces.Length > 1 ? pieces[1].Trim('<', '>') : "";
                if (pieces.Length < 2 || !long.TryParse(recipientIdText, out var recipientId) || recipientId <= 0)
                { await SafeReply(chatId, "الاستخدام: /reply <telegram_user_id> ثم أرسل الرد، أو /reply <telegram_user_id> نص الرسالة", reply, cancellationToken); return true; }
                if (!await authorization.IsApprovedAsync(recipientId, cancellationToken))
                { await SafeReply(chatId, "لم أجد مستخدماً معتمداً بهذا المعرّف للرد عليه.", reply, cancellationToken); return true; }
                if (pieces.Length == 2)
                {
                    var recipient = new RelayedMessageRecipient(adminId, recipientId, DateTimeOffset.UtcNow.AddDays(7));
                    _adminReplyFlows[adminId] = new AdminReplyFlow(recipient, DateTimeOffset.UtcNow.AddMinutes(10));
                    await SafeReply(chatId, "تمام، اكتب أو أرسل الآن الرد الذي تريد إيصاله له. /cancel للإلغاء.", reply, cancellationToken);
                    return true;
                }
                var replyText = string.Join(" ", pieces.Skip(2));
                try
                {
                    await reply(recipientId, $"💌 رسالة من المهندس محمد:\n{replyText}", cancellationToken);
                    await SafeReply(chatId, "تم إرسال ردك للمستخدم عبر وشوشني.", reply, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Administrator reply delivery failed ({ExceptionType}); message content and identifiers omitted.", exception.GetType().Name);
                    await SafeReply(chatId, "تعذر إرسال الرد للمستخدم. قد يكون حظر البوت أو لم يفتح المحادثة بعد.", reply, cancellationToken);
                }
                return true;
            case "/approve":
            case "/reject":
            case "/revoke":
                if (pieces.Length != 2 || !long.TryParse(pieces[1], out var targetId) || targetId <= 0)
                { await SafeReply(chatId, $"الاستخدام: {command} <telegram_user_id>", reply, cancellationToken); return true; }
                if (targetId == adminId)
                { await SafeReply(chatId, "لا يمكن تغيير صلاحية مسؤول البوت.", reply, cancellationToken); return true; }
                var current = await users.GetByTelegramIdAsync(targetId, cancellationToken);
                var wasReapproval = command == "/approve" && current?.Status == TelegramRegistrationStatus.Rejected;
                var targetStatus = command == "/approve" ? TelegramRegistrationStatus.Approved : TelegramRegistrationStatus.Rejected;
                IReadOnlyCollection<TelegramRegistrationStatus> allowed = command switch
                {
                    "/approve" => [TelegramRegistrationStatus.Pending, TelegramRegistrationStatus.Rejected],
                    "/reject" => [TelegramRegistrationStatus.Pending],
                    _ => [TelegramRegistrationStatus.Approved]
                };
                var updated = await users.SetStatusAsync(targetId, targetStatus, adminId, allowed, cancellationToken);
                if (updated is null)
                {
                    await SafeReply(chatId, current is null ? "لا يوجد طلب مسجل لهذا المعرّف." : command == "/reject" && current.Status == TelegramRegistrationStatus.Approved
                        ? "هذا المستخدم معتمد؛ إذا أردت سحب اعتماده استخدم /revoke <telegram_user_id>."
                        : $"لم يتغير الوضع؛ الحالة الحالية: {StatusArabic(current.Status)}.", reply, cancellationToken);
                    return true;
                }
                await SafeReply(chatId, command == "/revoke" ? "تم سحب صلاحية المستخدم. بقيت جلسة Moodle المشفرة محفوظة لكنها لن تستخدم ما دام الحساب غير معتمد." : targetStatus == TelegramRegistrationStatus.Approved ? "تم اعتماد المستخدم." : "تم رفض المستخدم أو إلغاء اعتماده.", reply, cancellationToken);
                await NotifyApplicantAsync(updated, reply, cancellationToken, wasReapproval);
                return true;
            default:
                break;
        }
        if (command == "/my_access")
        {
            await SafeReply(chatId, "حسابك مسؤول البوت ومعتمد دائماً.", reply, cancellationToken);
            return true;
        }
        return false;
    }

    private static bool TryRecognizeAdminMessageRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Trim().ToLowerInvariant()
            .Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي');
        var hasIntent = new[] { "بدي", "اريد", "ممكن", "لو سمحت", "حابب", "حاب", "وصل", "ابعث", "ابعت", "ارسل", "احكي", "خلي", "want", "send", "please", "can you", "could you", "I'd like" }
            .Any(normalized.Contains);
        var hasRecipient = (normalized.Contains("صاحب") && normalized.Contains("بوت"))
            || (normalized.Contains("مسؤول") && normalized.Contains("بوت"))
            || (normalized.Contains("ادمن") && normalized.Contains("بوت"))
            || normalized.Contains("للمهندس محمد") || normalized.Contains("المهندس محمد")
            || normalized.Contains("محمد") || normalized.Contains("mohammed")
            || normalized.Contains("للمهندس") || normalized.Contains("للمطور") || normalized.Contains("المطور تبعي")
            || normalized.Contains("للمسؤول") || normalized.Contains("للادمن")
            || (normalized.Contains("مدير") && normalized.Contains("بوت"))
            || (normalized.Contains("صاحب") && normalized.Contains("وشوشني"))
            || normalized.Contains("bot owner") || normalized.Contains("admin") || normalized.Contains("developer")
            || normalized.Contains("to the bot owner") || normalized.Contains("to the admin")
            || normalized.Contains("to the developer") || normalized.Contains("message the owner")
            || normalized.Contains("message the admin");
        var hasPayload = new[] { "رسالة", "صورة", "فيديو", "ملف", "مرفق", "كلام", "اشي", "شي", "خبر", "ملاحظة", "message", "photo", "picture", "video", "file" }
            .Any(normalized.Contains);
        return hasIntent && hasRecipient && hasPayload;
    }

    private static bool IsAdminReplyRequest(string text)
    {
        var normalized = text.Trim().ToLowerInvariant()
            .Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي');
        return normalized.Contains("بدي ارد") || normalized.Contains("اريد ارد") || normalized.Contains("بدي رد")
            || normalized.Contains("بدي اجاوب") || normalized.Contains("اريد اجاوب")
            || normalized.Contains("ارد على الرسالة") || normalized.Contains("ارد ع الرسالة")
            || normalized.Contains("رد على اخر رسالة") || normalized.Contains("رد ع اخر رسالة")
            || normalized.Contains("reply to the message") || normalized.Contains("reply to last message");
    }

    private async Task<RelayedMessageRecipient?> FindRelayedRecipientAsync(long botId, long administratorId,
        int administratorMessageId, CancellationToken cancellationToken)
    {
        var saved = await users.FindRelayReplyAsync(botId, administratorId, administratorMessageId, cancellationToken);
        return saved is long senderId ? new RelayedMessageRecipient(administratorId, senderId, DateTimeOffset.MaxValue) : null;
    }

    internal static bool IsAdministratorReplyNotice(string? text) =>
        text is AdministratorReplyHeader or AdministratorReplyNotice;

    internal static bool IsReplyToBotInPrivateChat(Message message, long botId) =>
        message.Chat.Type == ChatType.Private && message.From?.Id == message.Chat.Id
        && message.ReplyToMessage is { } original && original.Chat.Id == message.Chat.Id
        && original.From?.Id == botId;

    private static string BuildRelayNotice(Message message, string type)
    {
        var sender = message.From!;
        var name = string.Join(" ", new[] { sender.FirstName, sender.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (name.Length == 0) name = "غير متاح";
        var username = string.IsNullOrWhiteSpace(sender.Username) ? "غير متاح" : "@" + sender.Username;
        var profile = string.IsNullOrWhiteSpace(sender.Username) ? $"tg://user?id={sender.Id}" : $"https://t.me/{sender.Username}";
        return $"{RelayNoticeHeader}\n📦 النوع: {type}\n👤 المرسل: {name}\n🔹 Username: {username}\n🆔 Telegram ID: {sender.Id}\n🔗 محادثة المرسل: {profile}\n\n{RelayReplyHint}";
    }

    internal static long? ReadLegacyRelayRecipient(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        const string idPrefix = "🆔 Telegram ID: ";
        if (lines.Length != 8 || lines[0] != RelayNoticeHeader || !lines[4].StartsWith(idPrefix, StringComparison.Ordinal)
            || !long.TryParse(lines[4].AsSpan(idPrefix.Length), out var senderId) || senderId <= 0
            || (lines[7] != RelayReplyHint && lines[7] != $"للرد عليه: /reply {senderId} نص الرسالة"))
            return null;
        return senderId;
    }

    private async Task DeliverAdminReplyAsync(long administratorId, RelayedMessageRecipient recipient, Message message,
        Func<long, Message, CancellationToken, Task> relayMessageToUser,
        Func<long, string, CancellationToken, Task> reply,
        CancellationToken cancellationToken)
    {
        if (recipient.AdministratorId != administratorId || recipient.ExpiresAt <= DateTimeOffset.UtcNow
            || !await authorization.IsApprovedAsync(recipient.TelegramUserId, cancellationToken))
        {
            await SafeReply(message.Chat!.Id, "تعذر الرد: لم يعد حساب المرسل معتمداً أو انتهت صلاحية رابط الرد.", reply, cancellationToken);
            return;
        }
        if (!HasRelayableContent(message))
        {
            await SafeReply(message.Chat!.Id, "أرسل نصاً أو صورة أو فيديو أو ملفاً كرد، أو اكتب /cancel لإلغاء الرد.", reply, cancellationToken);
            return;
        }
        try
        {
            await relayMessageToUser(recipient.TelegramUserId, message, cancellationToken);
            await SafeReply(message.Chat!.Id, "وصل ردك للمستخدم عبر وشوشني 💌", reply, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Administrator reply forwarding failed ({ExceptionType}); message content and identifiers omitted.", exception.GetType().Name);
            await SafeReply(message.Chat!.Id, "تعذر إيصال الرد للمستخدم. تأكد أن المستخدم لم يحظر البوت وحاول مرة أخرى.", reply, cancellationToken);
        }
    }

    private static bool HasRelayableContent(Message message) =>
        !string.IsNullOrWhiteSpace(message.Text) || !string.IsNullOrWhiteSpace(message.Caption)
        || message.Photo is { Length: > 0 } || message.Video is not null || message.VideoNote is not null
        || message.Animation is not null || message.Document is not null || message.Audio is not null
        || message.Voice is not null;

    private static bool MatchesRelayContentType(Message message, MessageRelayContentType contentType) => contentType switch
    {
        MessageRelayContentType.Text => !string.IsNullOrWhiteSpace(message.Text),
        MessageRelayContentType.File => message.Document is not null || message.Audio is not null,
        MessageRelayContentType.Video => message.Video is not null,
        MessageRelayContentType.Voice => message.Voice is not null,
        MessageRelayContentType.Photo => message.Photo is { Length: > 0 },
        _ => false
    };

    private static string RelayContentTypeArabic(MessageRelayContentType contentType) => contentType switch
    {
        MessageRelayContentType.Text => "رسالة نصية",
        MessageRelayContentType.File => "ملف",
        MessageRelayContentType.Video => "فيديو",
        MessageRelayContentType.Voice => "فويس",
        MessageRelayContentType.Photo => "صورة",
        _ => "محتوى"
    };

    private static string RelayContentPrompt(MessageRelayContentType contentType) => contentType switch
    {
        MessageRelayContentType.Text => "اكتب الرسالة النصية التي تريد إيصالها.",
        MessageRelayContentType.File => "أرسل الملف كـ Document أو كملف صوتي.",
        MessageRelayContentType.Video => "أرسل الفيديو كفيديو من Telegram.",
        MessageRelayContentType.Voice => "أرسل تسجيلاً صوتياً (Voice) من Telegram.",
        MessageRelayContentType.Photo => "أرسل الصورة في المحادثة كصورة من Telegram.",
        _ => "أرسل المحتوى الذي تريد إيصاله."
    };

    private static string RelayContentMismatchText(MessageRelayContentType contentType) =>
        $"النوع المختار هو {RelayContentTypeArabic(contentType)}. {RelayContentPrompt(contentType)} أو أرسل /cancel للإلغاء.";

    private string AccessStatusText(TelegramRegistrationStatus? status) => status switch
    {
        TelegramRegistrationStatus.Pending => "طلبك قيد مراجعة المسؤول.",
        TelegramRegistrationStatus.Approved => "حسابك معتمد، ويمكنك استخدام خدمات وشوشني.",
        TelegramRegistrationStatus.Rejected => RejectedAccessNotice,
        _ => "لا يوجد طلب انضمام مسجل. أرسل /start لإنشاء طلب."
    };

    private static string FormatAssignmentCourseListError(MoodleAssignmentsResultKind kind) => kind switch
    {
        MoodleAssignmentsResultKind.Expired => "جلسة Moodle غير موجودة أو انتهت. أرسل /link لإعادة الربط.",
        MoodleAssignmentsResultKind.SessionRestoreFailed => "تعذر استرجاع جلسة Moodle المحفوظة. أرسل /link لإعادة ربط الحساب.",
        MoodleAssignmentsResultKind.Unavailable => MoodleAvailabilityMessages.TemporarilyUnavailable,
        _ => "تم فتح Moodle، لكن تعذر استخراج قائمة المساقات. لم أعتبر ذلك دليلاً على عدم وجود مساقات."
    };

    private async Task ReceiveAssignmentSubmissionContentAsync(Message message, AssignmentSubmissionFlow flow,
        Func<string, long, CancellationToken, Task<byte[]>> downloadFile,
        Func<long, string, CancellationToken, Task> reply,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken)
    {
        if (flow.ExpiresAt < DateTimeOffset.UtcNow)
        {
            ClearAssignmentSubmissionFlow(message.From!.Id);
            await SafeReply(message.Chat!.Id, "انتهت مهلة تجهيز التسليم. أرسل /submit_assignment للبدء من جديد.", reply, cancellationToken);
            return;
        }
        if (flow.Method == MoodleAssignmentSubmissionMethod.OnlineText)
        {
            var text = message.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith('/'))
            {
                await SafeReply(message.Chat!.Id, "أرسل النص المطلوب أو رابط الفيديو برسالة عادية، أو /cancel للإلغاء.", reply, cancellationToken);
                return;
            }
            if (text.Length > 20_000)
            {
                await SafeReply(message.Chat!.Id, "النص طويل جداً. أرسله على أجزاء أقصر (حد أقصى 20 ألف حرف).", reply, cancellationToken);
                return;
            }
            flow = flow with { PendingText = text, PendingFileName = null, PendingMimeType = null, PendingFileBytes = null, PendingFiles = [], RequireWordAndPdf = false,
                Step = AssignmentSubmissionStep.Confirm, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
            _assignmentSubmissionFlows[message.From!.Id] = flow;
            var preview = text.Length > 1200 ? text[..1200] + "… (معاينة مختصرة)" : text;
            await picker(message.Chat!.Id, $"معاينة التسليم\nالمساق: {flow.CourseName}\nالواجب: {flow.Assignment!.Title}\nالطريقة: نص إلكتروني\n\n{preview}\n\nهل تؤكد حفظه وتسليمه في Moodle؟",
                [ ("تأكيد التسليم", $"submitconfirm:{flow.RequestId:N}"), ("إلغاء", $"submitcancel:{flow.RequestId:N}") ], cancellationToken);
            return;
        }

        var document = message.Document;
        if (document is null)
        {
            await SafeReply(message.Chat!.Id, "هذا الواجب يتطلب ملفاً. أرسله كمرفق Document للحفاظ على الملف الأصلي، أو /cancel للإلغاء.", reply, cancellationToken);
            return;
        }
        var fileName = string.IsNullOrWhiteSpace(document.FileName) ? "submission" : Path.GetFileName(document.FileName);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var accepted = flow.Info?.AcceptedExtensions ?? [];
        if (flow.RequireWordAndPdf && extension is not (".pdf" or ".doc" or ".docx"))
        {
            await SafeReply(message.Chat!.Id, "تعليمات الواجب تتطلب ملف Word وملف PDF. أرسل أحد هذين النوعين (.doc أو .docx أو .pdf).", reply, cancellationToken);
            return;
        }
        if (accepted.Count > 0 && (string.IsNullOrWhiteSpace(extension) || !accepted.Contains(extension, StringComparer.OrdinalIgnoreCase)))
        {
            await SafeReply(message.Chat!.Id, $"امتداد الملف غير مقبول. الامتدادات التي يعرضها Moodle: {string.Join(", ", accepted)}.", reply, cancellationToken);
            return;
        }
        var maxBytes = Math.Min(flow.Info?.MaxFileBytes ?? MaxAssignmentFileBytes, MaxAssignmentFileBytes);
        if (document.FileSize is > 0 && document.FileSize > maxBytes)
        {
            await SafeReply(message.Chat!.Id, $"حجم الملف يتجاوز الحد الذي يسمح به الواجب ({FormatBytes(maxBytes)}).", reply, cancellationToken);
            return;
        }
        byte[] bytes;
        try { bytes = await downloadFile(document.FileId, maxBytes, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Could not download a Moodle assignment submission attachment ({ExceptionType}).", exception.GetType().Name);
            await SafeReply(message.Chat!.Id, "تعذر استلام الملف من Telegram. جرّب إرساله مرة أخرى.", reply, cancellationToken);
            return;
        }
        if (bytes.Length == 0 || bytes.LongLength > maxBytes)
        {
            if (bytes.Length > 0) CryptographicOperations.ZeroMemory(bytes);
            await SafeReply(message.Chat!.Id, "الملف فارغ أو يتجاوز الحجم المسموح.", reply, cancellationToken);
            return;
        }
        var pendingFiles = flow.PendingFiles ?? [];
        var maxFilesAllowed = Math.Max(1, flow.Info?.MaxFiles ?? 1);
        if (pendingFiles.Count >= maxFilesAllowed)
        {
            CryptographicOperations.ZeroMemory(bytes);
            await SafeReply(message.Chat!.Id, $"وصلت للحد الأقصى الذي يسمح به Moodle ({maxFilesAllowed} ملفات).", reply, cancellationToken);
            return;
        }
        if (pendingFiles.Any(file => string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            CryptographicOperations.ZeroMemory(bytes);
            await SafeReply(message.Chat!.Id, "وصلني ملف بهذا الاسم مسبقاً. أرسل الملف الآخر المطلوب أو تابع للمعاينة.", reply, cancellationToken);
            return;
        }
        pendingFiles = pendingFiles.Append(new PendingSubmissionFile(fileName, document.MimeType, bytes)).ToArray();
        flow = flow with { PendingText = null, PendingFileName = null, PendingMimeType = null,
            PendingFileBytes = null, PendingFiles = pendingFiles, Step = AssignmentSubmissionStep.CollectingFiles,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
        var missingRequired = MissingRequiredSubmissionFiles(flow);
        if (pendingFiles.Count >= maxFilesAllowed && missingRequired.Count == 0)
            flow = flow with { Step = AssignmentSubmissionStep.Confirm, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
        _assignmentSubmissionFlows[message.From!.Id] = flow;
        if (pendingFiles.Count >= maxFilesAllowed && missingRequired.Count > 0)
        {
            await SafeReply(message.Chat!.Id,
                $"وصلت للحد الأقصى الذي يسمح به Moodle ({maxFilesAllowed} ملفات)، لكن ما زال ينقص: {string.Join(" و", missingRequired)}. لم أبدأ التسليم؛ راجع ملفاتك أو تواصل مع المدرّس.",
                reply, cancellationToken);
            return;
        }
        if (pendingFiles.Count >= maxFilesAllowed && missingRequired.Count == 0)
        {
            await ShowAssignmentSubmissionConfirmationAsync(message.Chat!.Id, flow, picker, cancellationToken);
            return;
        }
        var nextStep = missingRequired.Count > 0
            ? $"الملفات المطلوبة الناقصة: {string.Join(" و", missingRequired)}. أرسل الملف الناقص."
            : "أرسل ملفاً آخر إذا كان مطلوباً، أو اضغط «متابعة للمعاينة» عندما تنتهي.";
        await picker(message.Chat!.Id,
            $"استلمت الملف ({pendingFiles.Count}/{maxFilesAllowed}): {fileName}\n{nextStep}",
            [ ("متابعة للمعاينة", $"submitfilesdone:{flow.RequestId:N}") ], cancellationToken);
    }

    private async Task HandleAssignmentSubmissionCallbackAsync(CallbackQuery callback,
        Func<long, string, CancellationToken, Task> reply,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        Func<long, Stream, string, CancellationToken, Task> sendDocument,
        CancellationToken cancellationToken, Action markAnswered)
    {
        if (callback.Message!.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From!.Id)
        { await answer(callback.Id, "استخدم هذه الخطوات في المحادثة الخاصة مع البوت.", cancellationToken); markAnswered(); return; }
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        { await answer(callback.Id, "حسابك غير معتمد لاستخدام خدمات Moodle.", cancellationToken); markAnswered(); return; }
        var parts = callback.Data!.Split(':');
        var confirmationAction = parts[0] is "submitconfirm" or "submitretry" or "submitfilesdone" or "submitcancel" or "submitedit" or "submitreplace";
        var argumentAction = parts[0] is "submitcourse" or "submitassign" or "submitmode" or "submitfile" or "submitdownload" or "submitdelete" or "submitdeleteyes";
        if ((!confirmationAction && !argumentAction)
            || parts.Length != (confirmationAction ? 2 : 3)
            || !Guid.TryParseExact(parts[1], "N", out var requestId))
        {
            const string invalidMessage = "زر التسليم غير صالح أو قديم. أرسل /submit_assignment للبدء من جديد.";
            await answer(callback.Id, invalidMessage, cancellationToken); markAnswered();
            await reply(callback.Message.Chat.Id, invalidMessage, cancellationToken);
            return;
        }
        if (!_assignmentSubmissionFlows.TryGetValue(callback.From.Id, out var flow) || flow.RequestId != requestId)
        {
            const string expiredMessage = "انتهت صلاحية خطوات التسليم أو لم تعد نشطة. أرسل /submit_assignment للبدء من جديد.";
            await answer(callback.Id, expiredMessage, cancellationToken); markAnswered();
            await reply(callback.Message.Chat.Id, expiredMessage, cancellationToken);
            return;
        }
        if (flow.ExpiresAt < DateTimeOffset.UtcNow)
        {
            ClearAssignmentSubmissionFlow(callback.From.Id);
            const string expiredMessage = "انتهت صلاحية خطوات التسليم. أرسل /submit_assignment للبدء من جديد.";
            await answer(callback.Id, expiredMessage, cancellationToken); markAnswered();
            await reply(callback.Message.Chat.Id, expiredMessage, cancellationToken);
            return;
        }

        if (parts[0] == "submitcancel")
        {
            ClearAssignmentSubmissionFlow(callback.From.Id);
            await answer(callback.Id, "تم إلغاء التسليم.", cancellationToken); markAnswered();
            try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, "تم إلغاء التسليم.", cancellationToken); } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug("Could not update cancelled submission prompt ({ExceptionType}).", ex.GetType().Name); }
            return;
        }
        if (parts[0] == "submitfilesdone" && flow.Step == AssignmentSubmissionStep.CollectingFiles)
        {
            var missing = MissingRequiredSubmissionFiles(flow);
            if (missing.Count > 0)
            {
                await answer(callback.Id, "ما زال في ملفات مطلوبة.", cancellationToken); markAnswered();
                await reply(callback.Message.Chat.Id, $"تعليمات الواجب تتطلب أيضاً: {string.Join(" و", missing)}. أرسل الملف الناقص أولاً.", cancellationToken);
                return;
            }
            flow = flow with { Step = AssignmentSubmissionStep.Confirm, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
            _assignmentSubmissionFlows[callback.From.Id] = flow;
            await answer(callback.Id, "جهزت الملفات للمعاينة.", cancellationToken); markAnswered();
            await edit(callback.Message.Chat.Id, callback.Message.MessageId, "تم استلام الملفات المطلوبة.", cancellationToken);
            await ShowAssignmentSubmissionConfirmationAsync(callback.Message.Chat.Id, flow, picker, cancellationToken);
            return;
        }
        if (parts[0] is "submitconfirm" or "submitretry" && flow.Step == AssignmentSubmissionStep.Submitting)
        {
            await answer(callback.Id, "التسليم قيد الإرسال بالفعل، انتظر النتيجة.", cancellationToken); markAnswered();
            return;
        }
        if (parts[0] == "submitcourse" && flow.Step == AssignmentSubmissionStep.ChooseCourse && int.TryParse(parts[2], out var courseId)
            && flow.Courses.TryGetValue(courseId, out var courseName))
        {
            await answer(callback.Id, "جارٍ تحميل واجبات المساق...", cancellationToken); markAnswered();
            try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, $"تم اختيار المساق: {courseName}", cancellationToken); } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug("Could not update assignment submission course prompt ({ExceptionType}).", ex.GetType().Name); }
            await SafeReply(callback.Message.Chat.Id, "⏳ جاري تحميل واجبات المساق...", reply, cancellationToken);
            var result = await moodleBrowser.GetAssignmentsForCourseAsync(callback.From.Id, courseId, cancellationToken);
            if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
            { ClearAssignmentSubmissionFlow(callback.From.Id); await SafeReply(callback.Message.Chat.Id, "تغير اعتماد حسابك أثناء الطلب؛ لم أعرض بيانات Moodle.", reply, cancellationToken); return; }
            if (result.Assignments.Count == 0)
            { _assignmentSubmissionFlows.TryRemove(callback.From.Id, out _); await SafeReply(callback.Message.Chat.Id, MoodleAssignmentMessageFormatter.Format(result, DateTimeOffset.UtcNow, moodleOptions.Value.TimeZoneId), reply, cancellationToken); return; }
            var assignments = result.Assignments.Take(100).ToArray();
            flow = flow with { Step = AssignmentSubmissionStep.ChooseAssignment, CourseId = courseId, CourseName = courseName, Assignments = assignments, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            _assignmentSubmissionFlows[callback.From.Id] = flow;
            var choices = assignments.Select((assignment, index) => (TruncateButtonLabel(assignment.Title), $"submitassign:{requestId:N}:{index}" )).ToArray();
            await picker(callback.Message.Chat.Id, result.Kind == MoodleAssignmentsResultKind.Partial
                ? "اختر الواجب. ملاحظة: قائمة الواجبات جزئية، لذلك قد لا تظهر كلها."
                : "اختر الواجب الذي تريد تسليمه:", choices, cancellationToken);
            return;
        }
        if (parts[0] == "submitassign" && flow.Step == AssignmentSubmissionStep.ChooseAssignment && int.TryParse(parts[2], out var index)
            && index >= 0 && index < flow.Assignments.Count)
        {
            await answer(callback.Id, "جارٍ فحص إعدادات التسليم...", cancellationToken); markAnswered();
            var assignment = flow.Assignments[index];
            var info = await moodleBrowser.GetAssignmentSubmissionInfoAsync(callback.From.Id, assignment, cancellationToken);
            if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
            { ClearAssignmentSubmissionFlow(callback.From.Id); await reply(callback.Message.Chat.Id, "تغير اعتماد حسابك أثناء الطلب؛ لم أعرض بيانات Moodle.", cancellationToken); return; }
            if (info.Kind != MoodleAssignmentSubmissionKind.Ready)
            { _assignmentSubmissionFlows.TryRemove(callback.From.Id, out _); await reply(callback.Message.Chat.Id, info.Message ?? "تعذر قراءة نموذج التسليم في Moodle.", cancellationToken); return; }
            flow = flow with { Step = AssignmentSubmissionStep.ChooseMethod, Assignment = assignment, Info = info,
                PendingFiles = [], RequireWordAndPdf = AssignmentRequiresWordAndPdf(assignment), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            _assignmentSubmissionFlows[callback.From.Id] = flow;
            var hasSubmission = assignment.Status is MoodleAssignmentStatus.Submitted or MoodleAssignmentStatus.SubmittedLate
                or MoodleAssignmentStatus.Draft or MoodleAssignmentStatus.Graded or MoodleAssignmentStatus.NeedsRevision;
            if (hasSubmission || (info.AllowsOnlineText && info.AllowsFiles))
            {
                var choices = new List<(string, string)>();
                if (hasSubmission && info.AllowsFiles) choices.Add(("تحرير التسليم", $"submitedit:{requestId:N}"));
                if (info.AllowsOnlineText) choices.Add(("نص إلكتروني / رابط", $"submitmode:{requestId:N}:text"));
                if (info.AllowsFiles) choices.Add(("رفع ملف", $"submitmode:{requestId:N}:file"));
                await picker(callback.Message.Chat.Id, "اختر شو بدك تعمل بهذا الواجب.", choices, cancellationToken);
            }
            else
            {
                var method = info.AllowsOnlineText ? MoodleAssignmentSubmissionMethod.OnlineText : MoodleAssignmentSubmissionMethod.File;
                flow = flow with { Step = AssignmentSubmissionStep.AwaitingContent, Method = method };
                _assignmentSubmissionFlows[callback.From.Id] = flow;
                await PromptForSubmissionContentAsync(callback.Message.Chat.Id, flow, reply, cancellationToken);
            }
            return;
        }
        if (parts[0] == "submitedit" && flow.Step is AssignmentSubmissionStep.ChooseMethod or AssignmentSubmissionStep.ManageFiles
            && flow.Assignment is { } selectedAssignment)
        {
            await answer(callback.Id, "جارٍ تحميل ملفات التسليم...", cancellationToken); markAnswered();
            var result = await moodleBrowser.ManageSubmissionFilesAsync(callback.From.Id, selectedAssignment, null, false, null, cancellationToken);
            if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken)) return;
            if (result.Message is not null || result.Files.Length == 0)
            {
                await reply(callback.Message.Chat.Id, result.Message ?? "ما في ملفات في هذا التسليم.", cancellationToken);
                return;
            }
            var menu = flow with { Step = AssignmentSubmissionStep.ManageFiles, RequestId = Guid.NewGuid(),
                SubmittedFiles = result.Files, DeleteFileIndex = null, CanUploadReplacement = false, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            if (!_assignmentSubmissionFlows.TryUpdate(callback.From.Id, menu, flow)) return;
            var choices = menu.SubmittedFiles.Select((name, i) => (TruncateButtonLabel(name), $"submitfile:{menu.RequestId:N}:{i}")).ToList();
            choices.Add(("إلغاء", $"submitcancel:{menu.RequestId:N}"));
            await picker(callback.Message.Chat.Id, "اختر الملف اللي بدك تنزّله أو تحذفه.", choices, cancellationToken);
            return;
        }
        if (parts[0] is "submitfile" or "submitdownload" or "submitdelete" or "submitdeleteyes"
            && flow.Step == AssignmentSubmissionStep.ManageFiles && flow.Assignment is { } managedAssignment
            && flow.SubmittedFiles is { } names && int.TryParse(parts[2], out var fileIndex)
            && fileIndex >= 0 && fileIndex < names.Length)
        {
            var chatId = callback.Message.Chat.Id;
            var file = names[fileIndex];
            var action = parts[0];
            var removeSubmission = names.Length == 1 && flow.Info?.AllowsOnlineText == false;
            if (action == "submitfile")
            {
                await answer(callback.Id, "", cancellationToken); markAnswered();
                await picker(chatId, file,
                    [("تنزيل", $"submitdownload:{requestId:N}:{fileIndex}"), ("حذف الملف", $"submitdelete:{requestId:N}:{fileIndex}"),
                     ("رجوع للملفات", $"submitedit:{requestId:N}")], cancellationToken);
                return;
            }
            if (action == "submitdelete")
            {
                var confirmation = flow with { DeleteFileIndex = fileIndex, RequestId = Guid.NewGuid() };
                if (!_assignmentSubmissionFlows.TryUpdate(callback.From.Id, confirmation, flow)) return;
                await answer(callback.Id, "", cancellationToken); markAnswered();
                var prompt = removeSubmission
                    ? $"«{file}» هو الملف الوحيد. هل تؤكد إزالة تسليم هذا الواجب من Moodle؟"
                    : $"تحذف «{file}» من تسليمك في Moodle وتحفظ التغيير؟";
                await picker(chatId, prompt,
                    [(removeSubmission ? "تأكيد إزالة التسليم" : "تأكيد الحذف", $"submitdeleteyes:{confirmation.RequestId:N}:{fileIndex}"),
                     ("رجوع للملفات", $"submitedit:{confirmation.RequestId:N}")], cancellationToken);
                return;
            }
            var delete = action == "submitdeleteyes";
            if (delete && (flow.DeleteFileIndex != fileIndex || !_assignmentSubmissionFlows.TryUpdate(callback.From.Id, flow with { DeleteFileIndex = null }, flow)))
            {
                await answer(callback.Id, "زر التأكيد لم يعد صالحاً.", cancellationToken); markAnswered();
                return;
            }
            await answer(callback.Id, delete ? "جارٍ حذف الملف من Moodle..." : "جارٍ تنزيل الملف من Moodle...", cancellationToken); markAnswered();
            var result = await moodleBrowser.ManageSubmissionFilesAsync(callback.From.Id, managedAssignment, file, delete,
                async (stream, name, ct) =>
                {
                    if (await authorization.IsApprovedAsync(callback.From.Id, ct))
                        await sendDocument(chatId, stream, name, ct);
                }, cancellationToken, removeSubmission: delete && removeSubmission);
            if (result.Message is not null && await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
            {
                var choices = new List<(string, string)> { ("رجوع للملفات", $"submitedit:{requestId:N}") };
                if (result.Deleted)
                {
                    var afterDelete = flow with { RequestId = Guid.NewGuid(), DeleteFileIndex = null,
                        SubmittedFiles = names.Where((_, i) => i != fileIndex).ToArray(),
                        CanUploadReplacement = true, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
                    if (!_assignmentSubmissionFlows.TryUpdate(callback.From.Id, afterDelete, flow with { DeleteFileIndex = null })) return;
                    choices[0] = ("رجوع للملفات", $"submitedit:{afterDelete.RequestId:N}");
                    choices.Add(("رفع ملفات بديلة", $"submitreplace:{afterDelete.RequestId:N}"));
                }
                await picker(chatId, result.Message, choices, cancellationToken);
            }
            return;
        }
        if (parts[0] == "submitreplace" && flow.Step == AssignmentSubmissionStep.ManageFiles
            && flow.CanUploadReplacement && flow.Assignment is { } replacementAssignment)
        {
            await answer(callback.Id, "جارٍ فحص إعدادات الرفع للواجب نفسه...", cancellationToken); markAnswered();
            var info = await moodleBrowser.GetAssignmentSubmissionInfoAsync(callback.From.Id, replacementAssignment, cancellationToken);
            if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken)) return;
            if (info.Kind != MoodleAssignmentSubmissionKind.Ready || !info.AllowsFiles)
            {
                await reply(callback.Message.Chat.Id, info.Message ?? "رفع الملفات غير متاح لهذا الواجب حالياً.", cancellationToken);
                return;
            }
            var available = info.MaxFiles - (flow.SubmittedFiles?.Length ?? 0);
            if (available <= 0)
            {
                await reply(callback.Message.Chat.Id, "وصل التسليم للحد الأقصى من الملفات في Moodle.", cancellationToken);
                return;
            }
            var upload = flow with { Step = AssignmentSubmissionStep.AwaitingContent, Method = MoodleAssignmentSubmissionMethod.File,
                Info = info with { MaxFiles = available }, PendingFiles = [], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            if (_assignmentSubmissionFlows.TryUpdate(callback.From.Id, upload, flow))
                await PromptForSubmissionContentAsync(callback.Message.Chat.Id, upload, reply, cancellationToken);
            return;
        }
        if (parts[0] == "submitmode" && flow.Step == AssignmentSubmissionStep.ChooseMethod)
        {
            var method = parts[2] switch { "text" => MoodleAssignmentSubmissionMethod.OnlineText, "file" => MoodleAssignmentSubmissionMethod.File, _ => (MoodleAssignmentSubmissionMethod?)null };
            if (method is null || (method == MoodleAssignmentSubmissionMethod.OnlineText && flow.Info?.AllowsOnlineText != true)
                || (method == MoodleAssignmentSubmissionMethod.File && flow.Info?.AllowsFiles != true))
            { await answer(callback.Id, "طريقة التسليم غير متاحة لهذا الواجب.", cancellationToken); markAnswered(); return; }
            flow = flow with { Step = AssignmentSubmissionStep.AwaitingContent, Method = method, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            _assignmentSubmissionFlows[callback.From.Id] = flow;
            await answer(callback.Id, "تم اختيار طريقة التسليم.", cancellationToken); markAnswered();
            await PromptForSubmissionContentAsync(callback.Message.Chat.Id, flow, reply, cancellationToken);
            return;
        }
        if (parts[0] is "submitconfirm" or "submitretry" && flow.Step == AssignmentSubmissionStep.Confirm && flow.Assignment is not null && flow.Method is not null)
        {
            var confirmedFlow = flow;
            flow = flow with { Step = AssignmentSubmissionStep.Submitting, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
            _assignmentSubmissionFlows[callback.From.Id] = flow;
            await answer(callback.Id, "جارٍ إرسال الواجب إلى Moodle...", cancellationToken); markAnswered();
            try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, "جارٍ إرسال الواجب إلى Moodle...", cancellationToken); } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug("Could not update submission confirmation ({ExceptionType}).", ex.GetType().Name); }
            try
            {
                if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
                {
                    ClearAssignmentSubmissionFlow(callback.From.Id);
                    await reply(callback.Message.Chat.Id, "تغير اعتماد حسابك؛ لم يتم إرسال الواجب.", cancellationToken);
                    return;
                }
                var files = (confirmedFlow.PendingFiles ?? []).Select(file => new MoodleAssignmentFile(file.FileName, file.MimeType, file.Contents)).ToArray();
                var result = await moodleBrowser.SubmitAssignmentAsync(callback.From.Id, confirmedFlow.Assignment!, confirmedFlow.Method!.Value,
                    confirmedFlow.PendingText, files, cancellationToken);
                if (result.Success)
                {
                    ClearAssignmentSubmissionFlow(callback.From.Id);
                    try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, result.Message, cancellationToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { logger.LogDebug("Could not update successful assignment submission prompt ({ExceptionType}).", ex.GetType().Name); }
                    return;
                }

                var retryFlow = confirmedFlow with { Step = AssignmentSubmissionStep.Confirm, ExpiresAt = DateTimeOffset.UtcNow.AddHours(24) };
                _assignmentSubmissionFlows[callback.From.Id] = retryFlow;
                var warning = result.Message.Contains("تأكد من حالته", StringComparison.OrdinalIgnoreCase)
                    || result.Message.Contains("لم أتمكن من التحقق", StringComparison.OrdinalIgnoreCase)
                    ? "\n\nتنبيه: Moodle لم يؤكد النتيجة بشكل قاطع. افحص حالة الواجب قبل إعادة المحاولة حتى لا يتكرر التسليم."
                    : "\n\nاحتفظت بالواجب والملف؛ تقدر تعيد المحاولة بدون إعادة الخطوات.";
                await picker(callback.Message.Chat.Id, $"{result.Message}{warning}",
                    [ ("إعادة محاولة التسليم", $"submitretry:{requestId:N}"), ("إلغاء", $"submitcancel:{requestId:N}") ], cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Moodle assignment submission attempt failed ({ExceptionType}); preserving pending submission for retry.", exception.GetType().Name);
                var retryFlow = confirmedFlow with { Step = AssignmentSubmissionStep.Confirm, ExpiresAt = DateTimeOffset.UtcNow.AddHours(24) };
                _assignmentSubmissionFlows[callback.From.Id] = retryFlow;
                await picker(callback.Message.Chat.Id, "تعذر إكمال محاولة التسليم بسبب خطأ اتصال أو خدمة. احتفظت بالنص والملف؛ أعد المحاولة من الزر بدون إعادة الخطوات. إذا كان Moodle قد استلم التسليم قبل انقطاع الاتصال، افحص حالة الواجب أولاً.",
                    [ ("إعادة محاولة التسليم", $"submitretry:{requestId:N}"), ("إلغاء", $"submitcancel:{requestId:N}") ], cancellationToken);
            }
            return;
        }
        await answer(callback.Id, "هذه الخطوة غير صالحة أو تم استخدامها. أرسل /submit_assignment للبدء من جديد.", cancellationToken); markAnswered();
    }

    private async Task PromptForSubmissionContentAsync(long chatId, AssignmentSubmissionFlow flow,
        Func<long, string, CancellationToken, Task> reply, CancellationToken cancellationToken)
    {
        if (flow.Method == MoodleAssignmentSubmissionMethod.OnlineText)
        {
            var asksVideoLink = flow.Assignment?.Description is { } description
                && (description.Contains("فيديو", StringComparison.OrdinalIgnoreCase) || description.Contains("video", StringComparison.OrdinalIgnoreCase))
                && (description.Contains("رابط", StringComparison.OrdinalIgnoreCase) || description.Contains("لينك", StringComparison.OrdinalIgnoreCase)
                    || description.Contains("link", StringComparison.OrdinalIgnoreCase) || description.Contains("youtube", StringComparison.OrdinalIgnoreCase)
                    || description.Contains("google drive", StringComparison.OrdinalIgnoreCase));
            var instruction = asksVideoLink
                ? "قرأت في تعليمات الواجب أنها تطلب رابط فيديو؛ أرسل الرابط في رسالة عادية وسأضعه في محرر النص."
                : "أرسل النص الذي تريد وضعه في محرر Moodle (ويمكن أن يكون رابطاً إذا طلبه المدرّس).";
            await reply(chatId, $"{instruction} لن أرسله قبل أن أعرض لك معاينة وتضغط تأكيد التسليم.", cancellationToken);
        }
        else
        {
            var info = flow.Info!;
            var accepted = info.AcceptedExtensions.Count == 0 ? "لم يحدد Moodle امتدادات ظاهرة" : string.Join(", ", info.AcceptedExtensions);
            var asksPdf = !flow.RequireWordAndPdf && flow.Assignment?.Description?.Contains("pdf", StringComparison.OrdinalIgnoreCase) == true;
            var requiredFiles = flow.RequireWordAndPdf ? "تعليمات الواجب تتطلب ملف Word (.doc أو .docx) وملف PDF؛ أرسل الملفين واحداً تلو الآخر." : "";
            var maxSize = info.MaxFileBytes.HasValue
                ? $"حد Moodle الظاهر لكل ملف: {FormatBytes(info.MaxFileBytes.Value)}. حد الاستلام في البوت لكل ملف: {FormatBytes(Math.Min(info.MaxFileBytes.Value, MaxAssignmentFileBytes))}"
                : $"لم يظهر حد Moodle؛ حد الاستلام في البوت {FormatBytes(MaxAssignmentFileBytes)}";
            var instruction = asksPdf ? "تعليمات الواجب تذكر PDF؛ تأكد أن ملفك PDF." : "";
            var maxFiles = info.MaxFiles > 0 ? $" الحد الأقصى لعدد الملفات: {info.MaxFiles}." : "";
            var attachmentInstructions = info.MaxFiles > 1
                ? "أرسل المرفقات كملفات (Document)، واحداً تلو الآخر، ثم اضغط «متابعة للمعاينة» عندما تنتهي."
                : "أرسل المرفق كملف (Document).";
            await reply(chatId, $"{requiredFiles} {instruction} {attachmentInstructions} الامتدادات المقبولة: {accepted}. {maxSize}.{maxFiles} سأعرض كل الملفات في معاينة واحدة قبل التسليم.".Trim(), cancellationToken);
        }
    }

    private async Task ShowAssignmentSubmissionConfirmationAsync(long chatId, AssignmentSubmissionFlow flow,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken)
    {
        var files = flow.PendingFiles ?? [];
        var fileSummary = string.Join("\n", files.Select(file => $"• {file.FileName} ({FormatBytes(file.Contents.LongLength)})"));
        var requiredNote = flow.RequireWordAndPdf ? "\nتم التحقق من وجود ملف Word وملف PDF." : "";
        await picker(chatId,
            $"معاينة التسليم\nالمساق: {flow.CourseName}\nالواجب: {flow.Assignment!.Title}\nالطريقة: { (flow.Method == MoodleAssignmentSubmissionMethod.File ? "ملفات" : "نص إلكتروني") }\n{fileSummary}{requiredNote}\n\nهل تؤكد رفعه وتسليمه في Moodle؟",
            [ ("تأكيد التسليم", $"submitconfirm:{flow.RequestId:N}"), ("إلغاء", $"submitcancel:{flow.RequestId:N}") ], cancellationToken);
    }

    private static IReadOnlyList<string> MissingRequiredSubmissionFiles(AssignmentSubmissionFlow flow)
    {
        if (!flow.RequireWordAndPdf) return [];
        var files = flow.PendingFiles ?? [];
        var names = files.Select(file => file.FileName).Concat(flow.CanUploadReplacement ? flow.SubmittedFiles ?? [] : []);
        var hasPdf = names.Any(name => Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
        var hasWord = names.Any(name => Path.GetExtension(name) is var extension
            && (extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) || extension.Equals(".docx", StringComparison.OrdinalIgnoreCase)));
        var missing = new List<string>();
        if (!hasWord) missing.Add("ملف Word (.doc أو .docx)");
        if (!hasPdf) missing.Add("ملف PDF");
        return missing;
    }

    private static bool AssignmentRequiresWordAndPdf(MoodleAssignment assignment)
    {
        var description = assignment.Description ?? "";
        var requiresWord = description.Contains("word", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(description, @"\.docx?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var requiresPdf = description.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(description, @"\.pdf\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return requiresWord && requiresPdf;
    }

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024d * 1024d):0.#} ميغابايت" : $"{bytes / 1024d:0.#} كيلوبايت";

    private void ClearAssignmentSubmissionFlow(long userId)
    {
        if (!_assignmentSubmissionFlows.TryRemove(userId, out var old)) return;
        if (old.PendingFileBytes is { Length: > 0 } bytes) CryptographicOperations.ZeroMemory(bytes);
        if (old.PendingFiles is not null)
            foreach (var file in old.PendingFiles)
                if (file.Contents.Length > 0) CryptographicOperations.ZeroMemory(file.Contents);
    }

    private async Task HandleAssignmentCourseCallbackAsync(
        CallbackQuery callback,
        Func<long, string, CancellationToken, Task> reply,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken,
        Action markAnswered)
    {
        if (callback.Message!.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From!.Id)
        {
            await answer(callback.Id, "افتح البوت في محادثة خاصة لاختيار المساق.", cancellationToken);
            markAnswered();
            return;
        }
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        {
            await answer(callback.Id, "حسابك غير معتمد لاستخدام خدمات Moodle.", cancellationToken);
            markAnswered();
            return;
        }

        var parts = callback.Data!.Split(':', 3);
        if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var requestId)
            || !int.TryParse(parts[2], out var courseId))
        {
            await answer(callback.Id, "اختيار المساق غير صالح.", cancellationToken);
            markAnswered();
            return;
        }
        if (!_assignmentCoursePickers.TryGetValue(callback.From.Id, out var current)
            || current.RequestId != requestId || current.ExpiresAt < DateTimeOffset.UtcNow
            || !current.Courses.TryGetValue(courseId, out var courseName))
        {
            await answer(callback.Id, "انتهت صلاحية قائمة المساقات. أرسل /my_assignments لعرضها من جديد.", cancellationToken);
            markAnswered();
            return;
        }
        if (!_assignmentCoursePickers.TryRemove(callback.From.Id, out var consumed) || consumed.RequestId != requestId)
        {
            if (consumed is not null) _assignmentCoursePickers.TryAdd(callback.From.Id, consumed);
            await answer(callback.Id, "تم استخدام هذا الاختيار أو انتهت صلاحيته. أرسل /my_assignments من جديد.", cancellationToken);
            markAnswered();
            return;
        }

        await answer(callback.Id, "جارٍ تحميل واجبات المساق...", cancellationToken);
        markAnswered();
        try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, $"تم اختيار المساق: {courseName}", cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { logger.LogDebug("Could not update the Moodle course picker message ({ExceptionType}); continuing with selected course.", exception.GetType().Name); }
        await SafeReply(callback.Message.Chat.Id, "⏳ جاري جلب واجبات المساق ومواعيدها من Moodle...", reply, cancellationToken);
        var result = await moodleBrowser.GetAssignmentsForCourseAsync(callback.From.Id, courseId, cancellationToken);
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        {
            await SafeReply(callback.Message.Chat.Id, "تم تغيير صلاحية حسابك أثناء تنفيذ الطلب؛ لم أرسل بيانات Moodle. تواصل مع مسؤول البوت.", reply, cancellationToken);
            return;
        }
        await ShowStudyViewAsync(callback.From.Id, callback.Message.Chat.Id, result, null, reply, picker, cancellationToken);
    }

    private async Task HandleExamCourseCallbackAsync(
        CallbackQuery callback,
        Func<long, string, CancellationToken, Task> reply,
        Func<string, string, CancellationToken, Task> answer,
        Func<long, int, string, CancellationToken, Task> edit,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken,
        Action markAnswered)
    {
        if (callback.Message!.Chat.Type != ChatType.Private || callback.Message.Chat.Id != callback.From!.Id)
        { await answer(callback.Id, "افتح البوت في محادثة خاصة لاختيار المساق.", cancellationToken); markAnswered(); return; }
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        { await answer(callback.Id, "حسابك غير معتمد لاستخدام خدمات Moodle.", cancellationToken); markAnswered(); return; }
        var parts = callback.Data!.Split(':', 3);
        if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var requestId) || !int.TryParse(parts[2], out var courseId))
        { await answer(callback.Id, "اختيار المساق غير صالح.", cancellationToken); markAnswered(); return; }
        if (!_examCoursePickers.TryGetValue(callback.From.Id, out var current) || current.RequestId != requestId
            || current.ExpiresAt < DateTimeOffset.UtcNow || !current.Courses.TryGetValue(courseId, out var courseName))
        { await answer(callback.Id, "انتهت صلاحية قائمة المساقات. أرسل /my_exams لعرضها من جديد.", cancellationToken); markAnswered(); return; }
        if (!_examCoursePickers.TryRemove(callback.From.Id, out var consumed) || consumed.RequestId != requestId)
        { if (consumed is not null) _examCoursePickers.TryAdd(callback.From.Id, consumed); await answer(callback.Id, "تم استخدام هذا الاختيار أو انتهت صلاحيته. أرسل /my_exams من جديد.", cancellationToken); markAnswered(); return; }
        await answer(callback.Id, "جارٍ تحميل اختبارات المساق...", cancellationToken); markAnswered();
        try { await edit(callback.Message.Chat.Id, callback.Message.MessageId, $"تم اختيار المساق: {courseName}", cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { logger.LogDebug("Could not update the Moodle exam course picker ({ExceptionType}).", exception.GetType().Name); }
        await SafeReply(callback.Message.Chat.Id, "⏳ جاري جلب اختبارات المساق من Moodle...", reply, cancellationToken);
        var result = await moodleBrowser.GetQuizzesAsync(callback.From.Id, courseId, cancellationToken);
        if (!await authorization.IsApprovedAsync(callback.From.Id, cancellationToken))
        { await SafeReply(callback.Message.Chat.Id, "تم تغيير صلاحية حسابك أثناء تنفيذ الطلب؛ لم أرسل بيانات Moodle. تواصل مع مسؤول البوت.", reply, cancellationToken); return; }
        await ShowStudyViewAsync(callback.From.Id, callback.Message.Chat.Id, null, result, reply, picker, cancellationToken);
    }

    private async Task ShowStudyViewAsync(long userId, long chatId, MoodleAssignmentsResult? assignments, MoodleQuizResult? exams,
        Func<long, string, CancellationToken, Task> reply,
        Func<long, string, IReadOnlyList<(string Text, string CallbackData)>, CancellationToken, Task> picker,
        CancellationToken cancellationToken)
    {
        var view = new StudyView(Guid.NewGuid(), assignments, exams, DateTimeOffset.UtcNow.AddMinutes(10));
        await SafeReply(chatId, FormatStudyView(view, MoodleStudyFilter.Pending), reply, cancellationToken);
        if (assignments?.Kind is not (MoodleAssignmentsResultKind.Success or MoodleAssignmentsResultKind.Partial)
            && exams?.Kind is not (MoodleQuizResultKind.Success or MoodleQuizResultKind.Partial)) return;

        foreach (var entry in _studyViews)
            if (entry.Value.ExpiresAt <= DateTimeOffset.UtcNow) _studyViews.TryRemove(entry);
        _studyViews[userId] = view;
        await picker(chatId, "فلترة العرض", [
            (assignments is null ? "📝 القادمة وغير المكتملة" : "📚 تحتاج تسليم", $"study:{view.Id:N}:Pending"),
            (assignments is null ? "✅ المكتملة" : "✅ المسلّمة", $"study:{view.Id:N}:Completed"),
            ("عرض الكل", $"study:{view.Id:N}:All")
        ], cancellationToken);
    }

    private async Task HandleStudyFilterAsync(CallbackQuery callback, Func<long, string, CancellationToken, Task> reply,
        Func<string, string, CancellationToken, Task> answer, Action markAnswered, CancellationToken cancellationToken)
    {
        var userId = callback.From.Id;
        var parts = callback.Data!.Split(':');
        if (callback.Message is not { } message || message.Chat.Type != ChatType.Private || message.Chat.Id != userId
            || !await authorization.IsApprovedAsync(userId, cancellationToken)
            || parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out var viewId)
            || parts[2] is not ("Pending" or "Completed" or "All")
            || !_studyViews.TryGetValue(userId, out var view) || view.Id != viewId || view.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await answer(callback.Id, "هذا العرض مش متاح. افتح قائمة الواجبات أو الامتحانات من جديد.", cancellationToken);
            markAnswered();
            return;
        }
        await answer(callback.Id, "تم تطبيق الفلتر.", cancellationToken);
        markAnswered();
        await SafeReply(message.Chat.Id, FormatStudyView(view, Enum.Parse<MoodleStudyFilter>(parts[2])), reply, cancellationToken);
    }

    private string FormatStudyView(StudyView view, MoodleStudyFilter filter) => view.Assignments is { } assignments
        ? MoodleStudyPlanner.FormatAssignments(assignments, filter, DateTimeOffset.UtcNow, moodleOptions.Value.TimeZoneId)
        : MoodleStudyPlanner.FormatExams(view.Exams!, filter, DateTimeOffset.UtcNow, moodleOptions.Value.TimeZoneId);

    private static string TruncateButtonLabel(string value) => value.Length <= 60 ? value : value[..57] + "…";

    private static string StatusArabic(TelegramRegistrationStatus status) => status switch
    {
        TelegramRegistrationStatus.Pending => "قيد المراجعة", TelegramRegistrationStatus.Approved => "معتمد", _ => "مرفوض/مسحوب الاعتماد"
    };

    private async Task NotifyApplicantAsync(TelegramUserRegistration registration, Func<long, string, CancellationToken, Task> reply, CancellationToken cancellationToken, bool wasReapproval = false)
    {
        var message = registration.Status == TelegramRegistrationStatus.Approved
            ? wasReapproval
                ? AccessNotificationMessages.Reapproved
                : "🎉 يا أهلاً وسهلاً فيك! صار حسابك معتمد، ونوّرت عيلة وشوشني 💛\nكنت مستنيك لدرجة إني جهّزت القهوة وفتحت الدفاتر 😄📚\n\nهسا بتقدر تربط حسابك الجامعي من Moodle. أرسل /link ونبدأ!"
            : RejectedAccessNotice;
        try { await reply(registration.TelegramUserId, message, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { logger.LogWarning("Could not notify Telegram user about access decision ({ExceptionType}); database status was saved.", exception.GetType().Name); }
    }

    private async Task SafeReply(long chatId, string text, Func<long, string, CancellationToken, Task> reply, CancellationToken cancellationToken)
    {
        foreach (var chunk in TelegramTextChunker.Split(text))
        {
            if (string.IsNullOrWhiteSpace(chunk)) continue;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await reply(chatId, chunk, cancellationToken);
                        break;
                    }
                    catch (Telegram.Bot.Exceptions.ApiRequestException ex) when
                        (attempt < 2 && ex.ErrorCode == 429 && ex.Parameters?.RetryAfter is > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(ex.Parameters.RetryAfter.Value), cancellationToken);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError("Failed to reply to Telegram ({ExceptionType}); response chunk length {Length}.", exception.GetType().Name, chunk.Length);
                return;
            }
        }
    }

    private static string FormatLinkResult(MoodleLinkResult result) => result.Kind switch
    {
        MoodleLinkResultKind.NoCourses => "تم التحقق من الحساب وحفظ الجلسة المشفّرة، وأظهرت صفحة Moodle رسالة صريحة بعدم وجود مساقات مسجلة حالياً.",
        MoodleLinkResultKind.Unavailable => MoodleAvailabilityMessages.TemporarilyUnavailable,
        MoodleLinkResultKind.CoursesNotDetected => "تم التحقق من الحساب وحفظ الجلسة المشفّرة، لكن لم أتعرف على عناصر المساقات في الصفحة. هذا لا يعني أن حسابك بلا مساقات؛ راجع سجل التشخيص ثم أرسل /my_courses لاحقاً.",
        MoodleLinkResultKind.UnexpectedRedirect => "تم التحقق من الحساب وحفظ الجلسة، لكن Moodle حوّل طلب المساقات إلى صفحة غير متوقعة. تحقق عبر /status ثم أعد المحاولة.",
        MoodleLinkResultKind.DashboardRedirect => "تم التحقق من الحساب وحفظ الجلسة، لكن صفحة المساقات أعادت توجيهي إلى لوحة Moodle. لم أعتبر ذلك دليلاً على عدم وجود مساقات.",
        MoodleLinkResultKind.Success when result.CoursesRetrieved => result.Courses.Count == 0
            ? "تم التحقق من حساب Moodle وحفظ الجلسة المشفّرة. لم تظهر مساقات مسجلة حالياً. أرسل /my_courses للمحاولة لاحقاً."
            : "تم ربط حساب Moodle وحفظ الجلسة المشفّرة. مساقاتك المسجلة:\n• " + string.Join("\n• ", result.Courses),
        MoodleLinkResultKind.Success => "تم التحقق من الحساب وحفظ الجلسة، لكن تعذر جلب المساقات الآن. أرسل /my_courses لإعادة المحاولة.",
        MoodleLinkResultKind.InvalidCredentials => "رفض Moodle تسجيل الدخول. تحقق من الرقم الجامعي وكلمة المرور ثم أرسل /link مجدداً.",
        MoodleLinkResultKind.ChallengeRequired => "يتطلب تسجيل الدخول تحققاً إضافياً (CAPTCHA أو MFA). لن أتجاوز هذا التحقق؛ أكمل تسجيل الدخول يدوياً ثم حاول مجدداً.",
        MoodleLinkResultKind.IdentityUnverified => "وصل تسجيل الدخول إلى صفحة Moodle، لكن تعذر التأكد من أن الحساب يطابق رقمك الجامعي. لم أحفظ الجلسة.",
        MoodleLinkResultKind.NotConfigured => "إعداد حفظ جلسة Moodle غير مكتمل. على مسؤول البوت ضبط Moodle__SessionEncryptionKey في Render أولاً.",
        MoodleLinkResultKind.Expired => "لا توجد جلسة Moodle صالحة. أرسل /link لربط الحساب.",
        _ => "تعذر إكمال تسجيل الدخول إلى Moodle حالياً. لم تُحفظ كلمة المرور. تحقق من توفر المنصة وحاول لاحقاً."
    };

    private static string FormatCourses(MoodleLinkResult result) => result.Kind switch
    {
        MoodleLinkResultKind.Expired => "الجلسة غير موجودة أو انتهت. أرسل /link لإعادة الربط.",
        MoodleLinkResultKind.NoCourses => "أظهرت صفحة Moodle رسالة صريحة بعدم وجود مساقات مسجلة حالياً.",
        MoodleLinkResultKind.CoursesNotDetected => "تم فتح حساب Moodle، لكن لم أتعرف على عناصر المساقات في الصفحة. هذا لا يعني أن حسابك بلا مساقات؛ تم تسجيل معلومات تشخيصية آمنة للمراجعة.",
        MoodleLinkResultKind.UnexpectedRedirect => "حوّل Moodle طلب المساقات إلى صفحة غير متوقعة. تحقق من الجلسة عبر /status ثم أعد المحاولة.",
        MoodleLinkResultKind.DashboardRedirect => "حوّل Moodle طلب المساقات إلى لوحة الحساب دون ظهور قائمة المساقات. لم أعتبر ذلك دليلاً على عدم وجود مساقات.",
        MoodleLinkResultKind.Success when result.CoursesRetrieved => "مساقاتك المسجلة في Moodle:\n• " + string.Join("\n• ", result.Courses),
        MoodleLinkResultKind.Unavailable => MoodleAvailabilityMessages.TemporarilyUnavailable,
        _ => "تعذر جلب المساقات من Moodle. أرسل /status للتحقق من الجلسة أو /link لإعادة الربط."
    };

    private enum LinkStep { StudentId, Password }
    private sealed record LinkFlow(LinkStep Step, string? StudentId, DateTimeOffset StartedAt);
    private sealed record ImageAttachment(string FileId, string MimeType, long? FileSize);
    private sealed record AudioAttachment(string FileId, string MimeType, long? FileSize);
    private enum AssignmentSubmissionStep { ChooseCourse, ChooseAssignment, ChooseMethod, AwaitingContent, CollectingFiles, Confirm, Submitting, ManageFiles }
    private sealed record AssignmentSubmissionFlow(Guid RequestId, AssignmentSubmissionStep Step,
        IReadOnlyDictionary<int, string> Courses, IReadOnlyList<MoodleAssignment> Assignments,
        int? CourseId, string? CourseName, MoodleAssignment? Assignment, MoodleAssignmentSubmissionInfo? Info,
        MoodleAssignmentSubmissionMethod? Method, string? PendingText, string? PendingFileName, string? PendingMimeType,
        byte[]? PendingFileBytes, DateTimeOffset ExpiresAt, IReadOnlyList<PendingSubmissionFile>? PendingFiles = null,
        bool RequireWordAndPdf = false, string[]? SubmittedFiles = null, int? DeleteFileIndex = null, bool CanUploadReplacement = false);
    private sealed record PendingSubmissionFile(string FileName, string? MimeType, byte[] Contents);
    private sealed record AssignmentCoursePicker(Guid RequestId, IReadOnlyDictionary<int, string> Courses, DateTimeOffset ExpiresAt);
    private sealed record StudyView(Guid Id, MoodleAssignmentsResult? Assignments, MoodleQuizResult? Exams, DateTimeOffset ExpiresAt);
    private enum MessageRelayContentType { Text, File, Video, Voice, Photo }
    private sealed record MessageRelayFlow(Guid RequestId, MessageRelayContentType? ContentType, DateTimeOffset ExpiresAt);
    private sealed record RelayedMessageRecipient(long AdministratorId, long TelegramUserId, DateTimeOffset ExpiresAt);
    private sealed record LegacyReplyConfirmation(Guid Id, long BotId, int RelayMessageId, long SenderId, Message Reply, DateTimeOffset ExpiresAt);
    private sealed record AdminReplyFlow(RelayedMessageRecipient Recipient, DateTimeOffset ExpiresAt);
}
