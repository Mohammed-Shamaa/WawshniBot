using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Wawshni.Bot.Services;

internal enum DeploymentProvider { Render, Vercel, GitHub }
internal sealed record DeploymentProject(string Id, string Name, string Scope, string? TeamId = null, string? Account = null);
internal sealed record DeploymentReceipt(string Id, string? Status);
internal sealed class DeploymentCommandException(string message) : Exception(message);

public sealed class ProjectDeploymentService(HttpClient http, IConfiguration configuration)
{
    internal async Task<IReadOnlyList<DeploymentProject>> ListProjectsAsync(DeploymentProvider provider, CancellationToken token)
    {
        var primary = ListAccountProjectsAsync(provider, null, token);
        var setting = provider == DeploymentProvider.Render ? "RenderApiKey" : "VercelToken";
        if (string.IsNullOrWhiteSpace(configuration[$"Deployments:Wisal:{setting}"]))
            return await primary;
        var inventories = await Task.WhenAll(primary, ListAccountProjectsAsync(provider, "Wisal", token));
        return inventories.SelectMany(projects => projects).DistinctBy(project => project.Id).ToArray();
    }

    private async Task<IReadOnlyList<DeploymentProject>> ListAccountProjectsAsync(DeploymentProvider provider, string? account, CancellationToken token)
    {
        var scope = account?.ToLowerInvariant() ?? "main";
        if (provider == DeploymentProvider.Render)
        {
            var projects = new List<DeploymentProject>();
            string? cursor = null;
            var cursors = new HashSet<string>();
            do
            {
                var path = "v1/services?limit=100&includePreviews=false";
                if (cursor != null) path += "&cursor=" + Uri.EscapeDataString(cursor);
                var page = await RequestAsync(provider, path, token, account: account);
                cursor = null;
                foreach (var entry in page.EnumerateArray())
                {
                    var service = entry.GetProperty("service");
                    projects.Add(new(service.GetProperty("id").GetString()!, service.GetProperty("name").GetString()!,
                        scope, Account: account));
                    cursor = ReadString(entry, "cursor");
                }
                if (cursor != null && !cursors.Add(cursor)) throw RepeatedPage(provider);
            } while (cursor != null);
            return projects.DistinctBy(project => project.Id).ToArray();
        }

        // A team-scoped token may use an explicit team ID. Other tokens discover their accessible teams.
        var teamId = configuration[ConfigurationKey("VercelTeamId", account)]?.Trim();
        if (!string.IsNullOrEmpty(teamId))
            return await ListVercelProjectsAsync(teamId, scope, account, token);

        var teams = await ReadVercelPagesAsync("v2/teams?limit=100", "teams", "until", account, token);
        if (teams.Count == 0)
            return await ListVercelProjectsAsync(null, scope, account, token);

        var teamProjects = new List<DeploymentProject>();
        foreach (var team in teams)
        {
            var id = team.GetProperty("id").GetString()!;
            teamProjects.AddRange(await ListVercelProjectsAsync(id, $"{scope}/{ReadString(team, "slug") ?? id}", account, token));
        }
        return teamProjects.DistinctBy(project => project.Id).ToArray();
    }

    internal async Task<IReadOnlyList<string>> ListGitHubRepositoriesAsync(CancellationToken token)
    {
        var repositories = new List<string>();
        for (var page = 1; ; page++)
        {
            var result = await RequestAsync(DeploymentProvider.GitHub, $"user/repos?affiliation=owner&per_page=100&page={page}", token);
            repositories.AddRange(result.EnumerateArray().Select(repo => repo.GetProperty("full_name").GetString()!));
            if (result.GetArrayLength() < 100) return repositories;
        }
    }

    internal async Task<DeploymentReceipt> RedeployAsync(DeploymentProvider provider, DeploymentProject project, CancellationToken token)
    {
        var id = Uri.EscapeDataString(project.Id);
        if (provider == DeploymentProvider.Render)
        {
            var deploy = await RequestAsync(provider, $"v1/services/{id}/deploys", token,
                new { clearCache = "do_not_clear" }, project.Account);
            return new(deploy.GetProperty("id").GetString()!, ReadString(deploy, "status"));
        }

        var team = TeamQuery(project.TeamId);
        var details = await RequestAsync(provider, $"v9/projects/{id}?{team.TrimStart('&')}", token, account: project.Account);
        if (!details.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object
            || !targets.TryGetProperty("production", out var production) || production.ValueKind != JsonValueKind.Object
            || ReadString(production, "id") is not { } deploymentId)
            throw new DeploymentCommandException($"مشروع {project.Name} ما ظهر إله نشر Production حالي على Vercel لإعادة نشره.");

        var result = await RequestAsync(provider, $"v13/deployments?forceNew=1{team}", token,
            new { name = project.Name, project = project.Id, deploymentId, target = "production" }, project.Account);
        return new(result.GetProperty("id").GetString()!, ReadString(result, "readyState"));
    }

    private async Task<IReadOnlyList<DeploymentProject>> ListVercelProjectsAsync(string? teamId, string scope, string? account, CancellationToken token)
    {
        var projects = await ReadVercelPagesAsync($"v10/projects?limit=100{TeamQuery(teamId)}", "projects", "from", account, token);
        return projects.Select(project => new DeploymentProject(project.GetProperty("id").GetString()!,
            project.GetProperty("name").GetString()!, scope, teamId, account)).ToArray();
    }

    private async Task<IReadOnlyList<JsonElement>> ReadVercelPagesAsync(string path, string collection, string cursorParameter, string? account, CancellationToken token)
    {
        var entries = new List<JsonElement>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            var url = cursor == null ? path : path + $"&{cursorParameter}=" + Uri.EscapeDataString(cursor);
            var page = await RequestAsync(DeploymentProvider.Vercel, url, token, account: account);
            if (page.ValueKind == JsonValueKind.Array)
            {
                entries.AddRange(page.EnumerateArray());
                break;
            }
            entries.AddRange(page.GetProperty(collection).EnumerateArray());
            cursor = page.TryGetProperty("pagination", out var pagination) && pagination.ValueKind == JsonValueKind.Object
                && pagination.TryGetProperty("next", out var next) && next.ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? next.ToString() : null;
            if (cursor != null && !cursors.Add(cursor)) throw RepeatedPage(DeploymentProvider.Vercel);
        } while (!string.IsNullOrEmpty(cursor));
        return entries;
    }

    private async Task<JsonElement> RequestAsync(DeploymentProvider provider, string path, CancellationToken token, object? body = null, string? account = null)
    {
        var (host, setting) = provider switch
        {
            DeploymentProvider.Render => ("https://api.render.com/", "RenderApiKey"),
            DeploymentProvider.Vercel => ("https://api.vercel.com/", "VercelToken"),
            _ => ("https://api.github.com/", "GitHubToken")
        };
        var credential = configuration[ConfigurationKey(setting, account)]?.Trim();
        if (string.IsNullOrWhiteSpace(credential))
            throw new DeploymentCommandException($"ربط {provider} بحاجة لإعداد Deployments__{setting} على خدمة وشوشني.");

        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, host + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.UserAgent.ParseAdd("WawshniBot");
        if (provider == DeploymentProvider.GitHub) request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new DeploymentCommandException($"صلاحية الاتصال بـ {provider} غير كافية لهذا الطلب. راجع المفتاح وصلاحياته.");
        if (!response.IsSuccessStatusCode)
            throw new DeploymentCommandException($"{provider} ما قبِل الطلب (HTTP {(int)response.StatusCode}).");

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        return json.RootElement.Clone();
    }

    private static string TeamQuery(string? id) => id == null ? "" : "&teamId=" + Uri.EscapeDataString(id);

    private static string ConfigurationKey(string setting, string? account) =>
        account == null ? $"Deployments:{setting}" : $"Deployments:{account}:{setting}";

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DeploymentCommandException RepeatedPage(DeploymentProvider provider) =>
        new($"تعذر إكمال قراءة المشاريع من {provider} لأن صفحة النتائج تكررت.");
}
