using Wawshni.Bot.Handlers;
using Wawshni.Bot.Moodle;
using Wawshni.Bot.Services;
using Xunit;

namespace Wawshni.Bot.Tests;

public sealed class MoodleStudyPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Assignment_filters_keep_submitted_files_reachable_and_distinguish_drafts()
    {
        var result = new MoodleAssignmentsResult(MoodleAssignmentsResultKind.Success, [
            Assignment("مشروع مُسلّم", MoodleAssignmentStatus.Submitted, 2),
            Assignment("تقرير مسودة", MoodleAssignmentStatus.Draft, 1),
            Assignment("حالة مجهولة", MoodleAssignmentStatus.Unavailable, 2)
        ]);
        var pending = MoodleStudyPlanner.FormatAssignments(result, MoodleStudyFilter.Pending, Now, "Asia/Jerusalem");
        Assert.Contains("تقرير مسودة", pending);
        Assert.DoesNotContain("مشروع مُسلّم", pending);
        Assert.DoesNotContain("حالة مجهولة", pending);
        var completed = MoodleStudyPlanner.FormatAssignments(result, MoodleStudyFilter.Completed, Now, "Asia/Jerusalem");
        Assert.Contains("مشروع مُسلّم", completed);
        Assert.Contains("/submit_assignment", completed);
    }

    [Fact]
    public void Week_displays_only_actionable_work_with_course_names_and_warns_on_partial_results()
    {
        var assignments = new MoodleAssignmentsResult(MoodleAssignmentsResultKind.Partial, [
            Assignment("واجب هذا الأسبوع", MoodleAssignmentStatus.NotSubmitted, 2),
            Assignment("واجب قديم", MoodleAssignmentStatus.NotSubmitted, -1),
            Assignment("واجب انتهى منه", MoodleAssignmentStatus.Graded, 1),
            Assignment("واجب الأسبوع القادم", MoodleAssignmentStatus.NotSubmitted, 7)
        ]);
        var exams = new MoodleQuizResult(MoodleQuizResultKind.Success, [
            Quiz("امتحان قادم", "لم تظهر محاولة مسجلة", 2, 3),
            Quiz("امتحان محلول", "Finished", 0, 2),
            Quiz("امتحان أغلق", "لم تظهر محاولة مسجلة", -2, -1),
            Quiz("امتحان حالته مجهولة", "غير متاح", 0, 2)
        ], 2, 2, 0, 0, 4, 0);
        var text = MoodleStudyPlanner.FormatWeek(assignments, exams, Now, "Asia/Jerusalem");
        Assert.Contains("النتائج جزئية", text);
        Assert.Contains("واجب هذا الأسبوع", text);
        Assert.Contains("المساق: برمجة", text);
        Assert.Contains("امتحان قادم", text);
        Assert.Contains("المساق: رياضيات", text);
        foreach (var excluded in new[] { "واجب قديم", "واجب انتهى منه", "واجب الأسبوع القادم", "امتحان محلول", "امتحان أغلق", "امتحان حالته مجهولة" })
            Assert.DoesNotContain(excluded, text);
    }

    [Theory]
    [InlineData("شو عليّ هالأسبوع؟")]
    [InlineData("What's due this week?")]
    public void Week_request_routes_to_the_moodle_summary(string message) =>
        Assert.Equal("/my_week", NaturalLanguageCommandRouter.MapToCommand(message));

    private static MoodleAssignment Assignment(string title, MoodleAssignmentStatus status, int dueDays) =>
        new(title, "برمجة", "https://moodle.example/mod/assign/view.php?id=1", null,
            Now.AddDays(dueDays), MoodleDateKnowledge.Known, null, null, status, null);

    private static MoodleQuiz Quiz(string title, string attempt, int opens, int closes) =>
        new(title, "رياضيات", "https://moodle.example/mod/quiz/view.php?id=2", Now.AddDays(opens),
            Now.AddDays(closes), "1", "15 دقيقة", "غير متاح", attempt, null, null, null, null, "غير متاح", "غير متاح");
}
