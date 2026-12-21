using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Wawshni.Bot.Handlers;
using Wawshni.Bot.Services;
using Xunit;

namespace Wawshni.Bot.Tests;

public sealed class ProjectDeploymentTests
{
    [Theory]
    [InlineData("بدي تعملي ريدبلوي لمشروع akeela في فيرسيل", "Vercel", "akeela")]
    [InlineData("اعمل ريدبلوي لـ WawshniBot على ريندر", "Render", "WawshniBot")]
    [InlineData("/redeploy render srv-123", "Render", "srv-123")]
    public void Parses_direct_deployment_requests(string text, string provider, string project)
    {
        var request = ProjectDeploymentCommand.Parse(text.Split(' ')[0], text);
        Assert.Equal(new ProjectDeploymentCommand(Enum.Parse<DeploymentProvider>(provider), project), request);
    }

    [Theory]
    [InlineData("ما بدي تعمل ريدبلوي لمشروع akeela في فيرسيل")]
    [InlineData("كيف ممكن أعمل ريدبلوي لمشروع akeela في فيرسيل؟")]
    public void Does_not_treat_questions_or_negations_as_deployments(string text) =>
        Assert.Null(ProjectDeploymentCommand.Parse(text.Split(' ')[0], text));

    [Fact]
    public void Recognizes_request_to_choose_a_project_and_explicit_followup()
    {
        Assert.Equal(new ProjectDeploymentCommand(DeploymentProvider.Vercel, ""),
            ProjectDeploymentCommand.Parse("بدي", "بدي اعمل ديبلوي لمشروع فيهم", DeploymentProvider.Vercel));
        Assert.Equal(new ProjectDeploymentCommand(DeploymentProvider.Vercel, "akeela"),
            ProjectDeploymentCommand.Parse("بدي", "بدي اعمل ديبلوي لمشروع akeela", DeploymentProvider.Vercel));
        Assert.Null(ProjectDeploymentCommand.Parse("akeela", "akeela", DeploymentProvider.Vercel));
        Assert.Equal(new ProjectDeploymentCommand(DeploymentProvider.Vercel, "wesal-platform"),
            ProjectDeploymentCommand.Parse("اعمل", "اعمل لي ديبلوي لمشروع وصال", DeploymentProvider.Vercel));
    }

    [Fact]
    public async Task Render_follows_service_cursors_and_deploys_the_selected_service()
    {
        using var client = new HttpClient(new FakeProvider((request, _) =>
        {
            Assert.Equal("Bearer fixture-render", request.Headers.Authorization?.ToString());
            var url = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("https://api.render.com/v1/services/srv-second/deploys", url);
                return """{"id":"dep-new","status":"created"}""";
            }
            if (url.EndsWith("&cursor=next%2Bpage", StringComparison.Ordinal))
                return """[{"service":{"id":"srv-second","name":"second","type":"web_service"}}]""";
            Assert.Equal("https://api.render.com/v1/services?limit=100&includePreviews=false", url);
            return """[{"cursor":"next+page","service":{"id":"srv-first","name":"first","type":"web_service"}}]""";
        }));
        var service = new ProjectDeploymentService(client, Config("RenderApiKey", "fixture-render"));
        var projects = await service.ListProjectsAsync(DeploymentProvider.Render, default);
        Assert.Equal(2, projects.Count);
        Assert.Equal(new DeploymentReceipt("dep-new", "created"),
            await service.RedeployAsync(DeploymentProvider.Render, projects[1], default));
    }

    [Fact]
    public async Task Vercel_redeploys_current_production_in_the_selected_team()
    {
        using var client = new HttpClient(new FakeProvider((request, body) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == "https://api.vercel.com/v2/teams?limit=100")
                return """{"teams":[{"id":"team_example","slug":"example"}]}""";
            if (url == "https://api.vercel.com/v10/projects?limit=100&teamId=team_example")
                return """{"projects":[{"id":"prj_example","name":"example"}]}""";
            if (url == "https://api.vercel.com/v9/projects/prj_example?teamId=team_example")
                return """{"targets":{"production":{"id":"dpl_live"}}}""";
            Assert.Equal("https://api.vercel.com/v13/deployments?forceNew=1&teamId=team_example", url);
            Assert.Equal(HttpMethod.Post, request.Method);
            using var payload = JsonDocument.Parse(body!);
            Assert.Equal("prj_example", payload.RootElement.GetProperty("project").GetString());
            Assert.Equal("dpl_live", payload.RootElement.GetProperty("deploymentId").GetString());
            Assert.Equal("production", payload.RootElement.GetProperty("target").GetString());
            return """{"id":"dpl_new","readyState":"QUEUED"}""";
        }));
        var service = new ProjectDeploymentService(client, Config("VercelToken", "fixture-vercel"));
        var project = Assert.Single(await service.ListProjectsAsync(DeploymentProvider.Vercel, default));
        Assert.Equal(new DeploymentReceipt("dpl_new", "QUEUED"),
            await service.RedeployAsync(DeploymentProvider.Vercel, project, default));
    }

    private static IConfiguration Config(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"Deployments:{key}"] = value }).Build();

    [Fact]
    public async Task Secondary_Render_project_redeploy_uses_secondary_credentials()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deployments:RenderApiKey"] = "primary",
            ["Deployments:Wisal:RenderApiKey"] = "secondary"
        }).Build();
        using var client = new HttpClient(new FakeProvider((request, _) =>
        {
            var account = request.Headers.Authorization?.Parameter;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("secondary", account);
                Assert.EndsWith("/srv-secondary/deploys", request.RequestUri!.AbsolutePath);
                return """{"id":"dep-new"}""";
            }
            return $$$"""[{"service":{"id":"srv-{{{account}}}","name":"shared"}}]""";
        }));
        var service = new ProjectDeploymentService(client, configuration);
        var projects = await service.ListProjectsAsync(DeploymentProvider.Render, default);
        Assert.Equal(2, projects.Count);
        var second = Assert.Single(projects, project => project.Scope == "wisal");
        Assert.Equal("dep-new", (await service.RedeployAsync(DeploymentProvider.Render, second, default)).Id);
    }

    private sealed class FakeProvider(Func<HttpRequestMessage, string?, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(request, body)) };
        }
    }
}
