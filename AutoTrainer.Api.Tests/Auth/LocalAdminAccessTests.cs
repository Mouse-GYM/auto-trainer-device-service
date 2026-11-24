using System.Net;
using AutoTrainer.Api.Auth;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AutoTrainer.Api.Tests.Auth;

public class LocalAdminAccessTests
{
    private static LocalAdminAccess Configured(params string[] addresses)
    {
        var access = new LocalAdminAccess();
        access.Configure(addresses);
        return access;
    }

    private static HttpContext Request(int localPort, string remote)
    {
        var http = new DefaultHttpContext();
        http.Connection.LocalPort = localPort;
        http.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        return http;
    }

    [Theory]
    [InlineData("http://127.0.0.1:8081")]
    [InlineData("http://[::1]:8081")]
    [InlineData("http://localhost:8081")]
    public void LoopbackOnlyBinding_EnablesTheExemption(string local)
    {
        Assert.True(Configured("http://0.0.0.0:8080", local).Enabled);
    }

    [Theory]
    [InlineData]
    [InlineData("http://0.0.0.0:8080")]
    [InlineData("http://0.0.0.0:8081")]
    [InlineData("http://[::]:8081")]
    [InlineData("http://*:8081")]
    [InlineData("http://+:8081")]
    [InlineData("http://127.0.0.1:8081", "http://0.0.0.0:8081")]
    public void AnyOtherBinding_LeavesItOff(params string[] addresses)
    {
        Assert.False(Configured(addresses).Enabled);
    }

    [Fact]
    public void IsLocal_OnlyOnTheAdminPortFromLoopback_WhileEnabled()
    {
        var access = Configured("http://0.0.0.0:8080", "http://127.0.0.1:8081");

        Assert.True(access.IsLocal(Request(8081, "127.0.0.1")));
        Assert.True(access.IsLocal(Request(8081, "::1")));
        Assert.False(access.IsLocal(Request(8080, "127.0.0.1")));   // nginx's path
        Assert.False(access.IsLocal(Request(8081, "10.0.0.5")));
        Assert.False(new LocalAdminAccess().IsLocal(Request(8081, "127.0.0.1")));
    }
}
