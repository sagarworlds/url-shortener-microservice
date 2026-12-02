using Microsoft.AspNetCore.Authentication.JwtBearer;
using Shortener.Gateway.Auth;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
        GatewaySecurityConfiguration.ConfigureJwtBearer(
            options,
            builder.Configuration["Authentication:Authority"]));

builder.Services.AddAuthorization(GatewaySecurityConfiguration.ConfigureAuthorization);

builder.Services.AddRateLimiter(GatewaySecurityConfiguration.ConfigureRateLimiter);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddServiceDiscoveryDestinationResolver()
    .AddTransforms(context =>
        context.AddRequestTransform(GatewaySecurityConfiguration.ApplyUserIdHeaderAsync));

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapDefaultEndpoints();
app.MapReverseProxy();

app.Run();
