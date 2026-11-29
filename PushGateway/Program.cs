using PushGateway;

// The Raindrop push gateway: forwards pushes that Raindrop servers have already encrypted to the device,
// to APNs or FCM, under the published app's own credentials. See docs/push-gateway.md.
var builder = WebApplication.CreateBuilder(args);

WebApplication app;

try
{
    var options = GatewayOptions.Load(builder.Configuration, Environment.GetEnvironmentVariables());
    builder.WebHost.UseUrls(options.Urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    app = GatewayApp.Build(builder, options);
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine($"The push gateway cannot start: {exception.Message}");
    return 1;
}

await app.RunAsync();
return 0;
