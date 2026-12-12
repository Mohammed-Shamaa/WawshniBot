using Wawshni.Bot.Handlers;
using Xunit;

namespace Wawshni.Bot.Tests;

public sealed class TelegramRelayReplyTests
{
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
