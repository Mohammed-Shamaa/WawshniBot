using Wawshni.Bot.Handlers;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Xunit;

namespace Wawshni.Bot.Tests;

public sealed class TelegramRelayReplyTests
{
    [Theory]
    [InlineData(ChatType.Private, 100, 100, 100, 200, true)]
    [InlineData(ChatType.Private, 101, 100, 100, 200, false)]
    [InlineData(ChatType.Private, 100, 100, 101, 200, false)]
    [InlineData(ChatType.Private, 100, 100, 100, 201, false)]
    [InlineData(ChatType.Group, 100, 100, 100, 200, false)]
    public void Reply_target_must_be_from_this_bot_in_the_same_private_chat(ChatType chatType, long senderId,
        long chatId, long originalChatId, long originalSenderId, bool expected)
    {
        var reply = new Message
        {
            Chat = new Chat { Id = chatId, Type = chatType },
            From = new User { Id = senderId },
            ReplyToMessage = new Message
            {
                Chat = new Chat { Id = originalChatId, Type = ChatType.Private },
                From = new User { Id = originalSenderId }
            }
        };

        Assert.Equal(expected, MessageHandler.IsReplyToBotInPrivateChat(reply, 200));
    }

    [Theory]
    [InlineData(MessageHandler.AdministratorReplyHeader, true)]
    [InlineData(MessageHandler.AdministratorReplyNotice, true)]
    [InlineData("رد من المهندس محمد", false)]
    [InlineData("كيف أرسل رسالة للمهندس محمد؟", false)]
    public void Recognizes_both_versions_of_the_admin_reply_notice(string text, bool expected)
    {
        Assert.Equal(expected, MessageHandler.IsAdministratorReplyNotice(text));
    }

    [Theory]
    [InlineData("للرد عليه: /reply 6000000001 نص الرسالة", 6000000001L)]
    [InlineData("للرد: اختار Reply على هاي الرسالة واكتب ردّك.", 6000000001L)]
    [InlineData("للرد عليه: /reply 6000000002 نص الرسالة", null)]
    public void Reads_a_candidate_for_confirmation_from_relay_notice(string footer, long? expected)
    {
        var notice = $"""
            📨 رسالة جديدة عبر وشوشني
            📦 النوع: ملف
            👤 المرسل: مستخدم تجريبي
            🔹 Username: غير متاح
            🆔 Telegram ID: 6000000001
            🔗 محادثة المرسل: tg://user?id=6000000001

            {footer}
            """;

        Assert.Equal(expected, MessageHandler.ReadLegacyRelayRecipient(notice));
    }
}
