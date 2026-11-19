using AutoTrainer.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

public class LoggableQueryTests
{
    private static HttpRequest Request(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        return context.Request;
    }

    [Fact]
    public void From_NoToken_ReturnsTheQueryUnchanged()
    {
        Assert.Equal("?page=2&sort=createdAt", LoggableQuery.From(Request("?page=2&sort=createdAt")));
    }

    [Fact]
    public void From_WithToken_DropsOnlyTheToken()
    {
        Assert.Equal("?id=abc", LoggableQuery.From(Request("?id=abc&access_token=secret")));
    }

    [Fact]
    public void From_TokenOnly_ReturnsEmpty()
    {
        Assert.Equal("", LoggableQuery.From(Request("?access_token=secret")));
    }

    [Fact]
    public void From_TokenKey_IsMatchedCaseInsensitively()
    {
        Assert.DoesNotContain("secret", LoggableQuery.From(Request("?Access_Token=secret&id=abc")));
    }
}
