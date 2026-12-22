using Lab.Bff;
using Lab.Common;
using Microsoft.Extensions.DependencyInjection.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("bff");
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISessionStore>(_ => PgSessionStore.FromEnvironment());

// Keycloak is reached over the lab network; the secret comes from the environment (compose.yaml), never from a file.
builder.Services.AddHttpClient("keycloak", c =>
{
    c.BaseAddress = new Uri("http://keycloak:8080");
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton(sp => new Keycloak(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("keycloak"),
    Environment.GetEnvironmentVariable("BFF_SECRET") ?? "",
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<Api>();

// /api goes to the gateway, with the session's access token in place of the cookie.
builder.Services.AddReverseProxy()
    .LoadFromMemory(Api.Routes, Api.Clusters)
    .AddTransforms(Api.SwapCookieForBearer);

var app = builder.Build();
if (app.Services.GetRequiredService<ISessionStore>() is PgSessionStore pg)
    await pg.CreateTables();
app.MapSignIn();
app.MapSignOut();
app.MapLabRoutes();
// The session, CSRF and refresh checks run after YARP picks the route and before it forwards.
app.MapReverseProxy(proxy => proxy.Use(proxy.ApplicationServices.GetRequiredService<Api>().Check));
app.Run();
