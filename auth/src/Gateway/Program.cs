using Lab.Common;
using Lab.Gateway;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("gateway");

// The gateway only lets in tokens meant for the payments API. Why a token was refused is logged, not sent back.
builder.Services.AddLabJwt("payments-api", o => o.Events = Rejections.Logged("gateway"));

builder.Services.AddReverseProxy().LoadFromMemory(Routes.All, Routes.Clusters);

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", () => "ok").AllowAnonymous();
app.MapReverseProxy();
app.Run();
