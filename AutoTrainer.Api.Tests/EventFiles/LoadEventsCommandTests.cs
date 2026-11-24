using System.Globalization;
using System.Text.Json;
using System.Net;
using System.Text;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.EventFiles;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class LoadEventsCommandTests
{
    private static readonly DateOnly Today = new(2026, 11, 24);

    [Theory]
    [InlineData("", "2026-11-23")]
    [InlineData("2026-11-11", "2026-11-11")]
    [InlineData("20261111", "2026-11-11")]
    public void TryParse_AcceptsAnOptionalDay(string args, string expected)
    {
        Assert.True(LoadEventsCommand.TryParse(args.Split('|', StringSplitOptions.RemoveEmptyEntries), Today, out var day, out _));
        Assert.Equal(DateOnly.Parse(expected, CultureInfo.InvariantCulture), day);
    }

    [Theory]
    [InlineData("2026-13-01")]
    [InlineData("13")]
    [InlineData("2026-11-11|2026-11-12")]
    public void TryParse_RejectsAnythingElse(string args)
    {
        Assert.False(LoadEventsCommand.TryParse(args.Split('|'), Today, out _, out var error));
        Assert.NotNull(error);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, JsonDefaults.CamelCase), Encoding.UTF8,
            "application/json")
    };

    private static EventLoadResult Result(int conflicts = 0) => new(new DateOnly(2026, 11, 11), "agx003", "/d",
        ["/d/h00.csv"], [5, 6], new Dictionary<ApiEventKind, EventKindCounts>
        {
            [ApiEventKind.SessionStarted] = new(2, 0, 0, 0),
            [ApiEventKind.AlarmChanged] = new(0, 0, 0, 0)
        }, 1, [new EventLoadProblem(EventLoadProblemKind.UnreadableRow, "/d/h00.csv", 9, null, "bad row")],
        [.. Enumerable.Range(0, conflicts).Select(i => new EventConflict("/d/h00.csv", i, ApiEventKind.AlarmChanged,
            new EventIdentity(new DateTime(2026, 11, 11, 7, 0, 0, DateTimeKind.Utc), i), "", $"detail {i}"))],
        ["unclosed-session"], true);

    private static async Task<(int Code, string Output, FakeHandler Handler)> RunAsync(
        Func<HttpRequestMessage, HttpResponseMessage> respond, params string[] args)
    {
        var handler = new FakeHandler(respond);
        var output = new StringWriter();
        var code = await LoadEventsCommand.RunAsync(["load-events", .. args], output, handler);
        return (code, output.ToString(), handler);
    }

    [Fact]
    public async Task PostsTheDayToTheLocalAdminPort_AndPrintsTheResult()
    {
        var (code, output, handler) = await RunAsync(_ => Json(HttpStatusCode.OK, Result()), "2026-11-11");

        Assert.Equal(0, code);
        Assert.Equal("http://127.0.0.1:8081/device/eventloads", handler.Request!.RequestUri!.ToString());
        Assert.Contains("\"day\":\"2026-11-11\"", handler.Body);
        Assert.Contains("SessionStarted", output);
        Assert.DoesNotContain("AlarmChanged", output);
        Assert.Contains("Unclosed sessions (1):", output);
        Assert.Contains("unclosed-session", output);
        Assert.Contains("Problems (1):", output);
        Assert.Contains("Missing hours:  5, 6", output);
    }

    [Fact]
    public async Task Status422_PrintsTheLoadersMessage()
    {
        var (code, output, _) = await RunAsync(_ => Json(HttpStatusCode.UnprocessableEntity, "refused: today"));

        Assert.Equal(1, code);
        Assert.Contains("refused: today", output);
    }

    [Fact]
    public async Task OtherStatuses_AndARefusedConnection_Fail()
    {
        Assert.Equal(1, (await RunAsync(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))).Code);

        var (code, output, _) = await RunAsync(_ => throw new HttpRequestException("connection refused"));
        Assert.Equal(1, code);
        Assert.Contains("not running on 127.0.0.1:8081", output);
    }

    [Fact]
    public async Task LongSections_AreCapped()
    {
        var (_, output, _) = await RunAsync(_ => Json(HttpStatusCode.OK, Result(conflicts: 60)));

        Assert.Contains("detail 49", output);
        Assert.DoesNotContain("detail 50", output);
        Assert.Contains("… and 10 more", output);
    }

    [Fact]
    public async Task BadArguments_PrintUsage()
    {
        var (code, output, _) = await RunAsync(_ => throw new InvalidOperationException(), "nope");

        Assert.Equal(1, code);
        Assert.Contains("Usage:", output);
    }
}
