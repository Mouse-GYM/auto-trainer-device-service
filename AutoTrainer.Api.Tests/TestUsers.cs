using System.Security.Claims;
using AutoTrainer.Api.Auth;

namespace AutoTrainer.Api.Tests;

internal static class TestUsers
{
    public static ClaimsPrincipal Anonymous => new(new ClaimsIdentity());

    public static ClaimsPrincipal Signed(string sub, params string[] groups) =>
        new(new ClaimsIdentity(
            [new Claim(CognitoClaims.Subject, sub), .. groups.Select(g => new Claim(CognitoClaims.Groups, g))],
            authenticationType: "Test"));
}
