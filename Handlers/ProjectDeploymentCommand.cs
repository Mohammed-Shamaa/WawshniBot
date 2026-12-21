using System.Text.RegularExpressions;

namespace Wawshni.Bot.Handlers;

using Wawshni.Bot.Services;

internal sealed partial record ProjectDeploymentCommand(DeploymentProvider? Provider, string? Project = null)
{
    internal static ProjectDeploymentCommand? Parse(string command, string text, DeploymentProvider? lastProvider = null)
    {
        if (command == "/github_repos") return new(DeploymentProvider.GitHub);
        if (command is "/deploy_projects" or "/redeploy")
        {
            var words = text.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var provider = words.Length > 1 ? ParseProvider(words[1]) : null;
            return new(provider, command == "/redeploy" ? words.ElementAtOrDefault(2) ?? "" : null);
        }

        var request = NaturalRedeploy().Match(text.Replace("ـ", ""));
        if (!request.Success)
        {
            var followup = NaturalDeployFollowup().Match(text.Replace("ـ", ""));
            if (!followup.Success) return null;
            var projectName = followup.Groups["project"].Value.Trim();
            return new(lastProvider, projectName == "وصال" ? "wesal-platform" : projectName);
        }
        var project = request.Groups["project"].Value.Trim(' ', '"', '\'', '«', '»');
        return new(ParseProvider(request.Groups["provider"].Value), project);
    }

    private static DeploymentProvider? ParseProvider(string name) => name.ToLowerInvariant() switch
    {
        "render" or "ريندر" or "رندر" => DeploymentProvider.Render,
        "vercel" or "فيرسيل" or "فيرسل" or "فيرسِل" => DeploymentProvider.Vercel,
        _ => null
    };

    [GeneratedRegex("""^(?:(?:بدي|بدّي|ممكن|لو سمحت)\s+)?(?:(?:تعمل(?:لي|ي)?|اعملي|اعمل|تسوي|سوّي)\s+)?(?:ريدبلوي|ريديبلوي|إعادة نشر|اعادة نشر|redeploy)\s+(?:ل(?:مشروع\s+)?|مشروع\s+)?(?<project>[a-z0-9_«»"' -]+?)\s+(?:في|على|ع|ب|on)\s*(?<provider>render|vercel|ريندر|رندر|فيرسيل|فيرسل|فيرسِل)[.!؟?]?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NaturalRedeploy();

    [GeneratedRegex("""^(?:(?:بدي|بدّي|ممكن)\s+)?(?:(?:[اأ]عمل(?:لي|\s+لي)?|تعمل(?:لي|ي|\s+لي)?)\s+)?(?:ديبلوي|ريدبلوي|ريديبلوي|إعادة نشر|اعادة نشر|deploy|redeploy)(?:\s+(?:لمشروع|مشروع)\s+(?:فيهم|منهم|(?<project>[a-z0-9_-]+|وصال)))?[؟?.!]?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NaturalDeployFollowup();
}
