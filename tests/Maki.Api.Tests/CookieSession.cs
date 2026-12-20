using System.Net.Http.Json; using Maki.Api.Auth; using Microsoft.AspNetCore.Identity; using Microsoft.AspNetCore.Mvc.Testing;
namespace Maki.Api.Tests;
internal static class CookieSession {
    public static void EnsureWebRoot() {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
            var api = Path.Combine(dir.FullName, "src", "Maki.Api");
            if (File.Exists(Path.Combine(api, "Maki.Api.csproj"))) { Directory.CreateDirectory(Path.Combine(api, "wwwroot")); return; }
        }
    }
    public static async Task<int> SignInAsync(WebApplicationFactory<Program> factory, HttpClient client, MakiUser user, string password) {
        using (var scope = factory.Services.CreateScope()) { var created = await scope.ServiceProvider.GetRequiredService<UserManager<MakiUser>>().CreateAsync(user, password); Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description))); }
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = user.UserName, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = login.Headers.GetValues("Set-Cookie").Select(c => c.Split(';', 2)[0]).Last(c => c.StartsWith(AntiforgeryTokenMiddleware.CookieName + "=", StringComparison.Ordinal))
            [(AntiforgeryTokenMiddleware.CookieName.Length + 1)..];
        client.DefaultRequestHeaders.Add(AntiforgeryCookieFilter.HeaderName, Uri.UnescapeDataString(token)); return user.Id;
    }
}
