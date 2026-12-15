using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace WrapperApi.Tests;

[Collection("api")]
public class ClientSecretTests(ApiFixture api)
{
    private static string Secrets(Client client) => $"/clients/{client.ClientId}/secrets";

    [Fact]
    public async Task A_client_manages_only_its_own_secrets()
    {
        var (http, own) = await api.ClientAsync();
        var (_, other) = await api.ClientAsync(c => c.CanActForUsers = true);

        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(Secrets(other), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Secrets(other))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/clients/does-not-exist/secrets", null)).StatusCode);
        await using var db = api.NewDb();
        Assert.False(await db.ClientSecrets.AnyAsync(s => s.ClientId == other.Id));

        var created = await (await http.PostAsync(Secrets(own), null)).Content.ReadFromJsonAsync<JsonElement>();
        var login = await http.PostAsJsonAsync("/clients/connect",
            new { clientId = own.ClientId, clientSecret = created.GetProperty("secret").GetString() });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(1, (await http.GetFromJsonAsync<JsonElement>(Secrets(own))).GetArrayLength());
    }

    [Fact]
    public async Task Admins_manage_all_secrets_and_only_they_revoke()
    {
        var (admin, _) = await api.UserAsync("Admin");
        var (user, _) = await api.UserAsync();
        var (http, client) = await api.ClientAsync();

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(Secrets(client), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/clients/does-not-exist/secrets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync(Secrets(client), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(Secrets(client))).StatusCode);

        var id = (await admin.GetFromJsonAsync<JsonElement>(Secrets(client)))[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Forbidden, (await http.DeleteAsync($"{Secrets(client)}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{Secrets(client)}/{id}")).StatusCode);
    }
}
