using System.Globalization;
using Wawshni.Bot.Moodle;

namespace Wawshni.Bot.Handlers;

internal enum MoodleStudyFilter { Pending, Completed, All }

internal static class MoodleStudyPlanner
{
    internal static bool NeedsSubmission(MoodleAssignment assignment) =>
        assignment.Status is MoodleAssignmentStatus.NotSubmitted or MoodleAssignmentStatus.Draft or MoodleAssignmentStatus.NeedsRevision;

    internal static bool HasFinished(MoodleQuiz quiz) =>
        quiz.AttemptStatus is "Finished" or "مكتملة" or "مكتمل" or "منتهية" or "منتهي";

    internal static bool CanStillAttempt(MoodleQuiz quiz, DateTimeOffset now) =>
        !HasFinished(quiz)
        && (quiz.ClosesAt is null || quiz.ClosesAt >= now)
        && quiz.AttemptStatus is "لم تظهر محاولة مسجلة" or "لم تبدأ" or "In progress" or "قيد التنفيذ" or "Abandoned" or "Overdue"
        && quiz.FurtherAttempts == "غير متاح"
        && quiz.Availability is not ("انتهى موعد الاختبار" or "You can no longer attempt this quiz" or "لم يعد بإمكانك محاولة هذا الاختبار")
        && (quiz.OpensAt > now || quiz.Availability is not ("This quiz is currently not available" or "This quiz is not available"
            or "هذا الاختبار غير متاح حالياً" or "هذا الاختبار غير متاح حاليا" or "الاختبار غير متاح حالياً"));

    internal static string FormatAssignments(MoodleAssignmentsResult result, MoodleStudyFilter filter, DateTimeOffset now, string zone)
    {
        if (filter == MoodleStudyFilter.All || result.Kind is not (MoodleAssignmentsResultKind.Success or MoodleAssignmentsResultKind.Partial))
            return MoodleAssignmentMessageFormatter.Format(result, now, zone);
        var items = result.Assignments.Where(filter == MoodleStudyFilter.Pending ? NeedsSubmission : MoodleAssignmentExtractor.IsConfirmedSubmitted).ToArray();
        var heading = filter == MoodleStudyFilter.Pending ? "📚 واجبات تحتاج تسليم" : "✅ واجبات مسلّمة";
        return FormatSelection(heading, items.Select(a => (a.Course, a.Title, a.DueAt,
            a.Status == MoodleAssignmentStatus.Draft ? "مسودة" : a.Status == MoodleAssignmentStatus.NeedsRevision ? "يحتاج تعديل" : "", a.Url)),
            zone, result.Kind == MoodleAssignmentsResultKind.Partial) + "\n\nلتنزيل أو حذف ملفات واجب مسلّم، أرسل /submit_assignment.";
    }

    internal static string FormatExams(MoodleQuizResult result, MoodleStudyFilter filter, DateTimeOffset now, string zone)
    {
        if (filter == MoodleStudyFilter.All || result.Kind is not (MoodleQuizResultKind.Success or MoodleQuizResultKind.Partial))
            return MoodleQuizMessageFormatter.Format(result, zone);
        var items = result.Quizzes.Where(q => filter == MoodleStudyFilter.Pending ? CanStillAttempt(q, now) : HasFinished(q)).ToArray();
        if (items.Length == 0)
            return FormatSelection(filter == MoodleStudyFilter.Pending ? "📝 اختبارات قادمة أو لم تكتمل" : "✅ اختبارات مكتملة",
                [], zone, result.Kind == MoodleQuizResultKind.Partial);
        return (filter == MoodleStudyFilter.Pending ? "📝 اختبارات قادمة أو لم تكتمل\n\n" : "✅ اختبارات مكتملة\n\n")
            + MoodleQuizMessageFormatter.Format(result with { Quizzes = items }, zone);
    }

    internal static string FormatWeek(MoodleAssignmentsResult assignments, MoodleQuizResult exams, DateTimeOffset now, string zone)
    {
        var end = now.AddDays(7);
        var assignmentRows = assignments.Assignments
            .Where(a => NeedsSubmission(a) && a.DueAt is { } due && due >= now && due < end)
            .Select(a => (a.Course, a.Title, a.DueAt, "تسليم واجب", a.Url));
        var examRows = exams.Quizzes
            .Where(q => CanStillAttempt(q, now)
                && (q.OpensAt is { } opens && opens >= now && opens < end
                    || q.ClosesAt is { } closes && closes >= now && closes < end))
            .Select(q => (q.Course, q.Title,
                q.OpensAt > now && q.OpensAt < end ? q.OpensAt : q.ClosesAt,
                q.OpensAt > now && q.OpensAt < end ? "يفتح الاختبار" : "يغلق الاختبار", q.Url));
        var partial = assignments.Kind != MoodleAssignmentsResultKind.Success || exams.Kind != MoodleQuizResultKind.Success;
        var result = FormatSelection("📅 شو عليّ هالأسبوع؟ — من هسا وللـ7 أيام الجاية",
            assignmentRows.Concat(examRows), zone, partial);
        if (assignments.Kind is MoodleAssignmentsResultKind.Expired or MoodleAssignmentsResultKind.SessionRestoreFailed
            || exams.Kind is MoodleQuizResultKind.Expired or MoodleQuizResultKind.SessionRestoreFailed)
            result += "\nجلسة Moodle بحاجة لإعادة الربط عبر /link.";
        return result;
    }

    private static string FormatSelection(string heading,
        IEnumerable<(string Course, string Title, DateTimeOffset? Date, string Label, string Url)> rows, string zone, bool partial)
    {
        var lines = new List<string> { heading };
        if (partial) lines.Add("النتائج جزئية. تعذر التحقق من بعض بيانات Moodle.");
        foreach (var row in rows.OrderBy(r => r.Date ?? DateTimeOffset.MaxValue).ThenBy(r => r.Course).ThenBy(r => r.Title))
        {
            var detail = row.Date is { } date ? FormatDate(date, zone) : "الموعد غير متاح";
            if (row.Label.Length > 0) detail = row.Label + " — " + detail;
            lines.Add($"\n• {row.Title}\n  المساق: {row.Course}\n  {detail}\n  {row.Url}");
        }
        if (lines.Count == (partial ? 2 : 1))
            lines.Add(partial ? "ما ظهر شيء مطابق في البيانات المتاحة." : "ما في عناصر مطابقة لهذا العرض.");
        return string.Join("\n", lines);
    }

    private static string FormatDate(DateTimeOffset value, string zone)
    {
        try { value = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(value, zone); }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        return value.ToString("ddd dd MMM - HH:mm", CultureInfo.GetCultureInfo("ar"));
    }
}
