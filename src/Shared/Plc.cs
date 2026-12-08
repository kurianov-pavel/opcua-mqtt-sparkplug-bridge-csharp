using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace Shared;

/// <summary>Opens an OPC UA session to the simulator. Used by the bridge and by LineDriver.</summary>
public static class Plc
{
    /// <summary>
    /// Anonymous user, SecurityPolicy None, every server certificate accepted.
    /// That is fine for a simulator on the same machine and nowhere else.
    /// </summary>
    public static async Task<ISession> ConnectAsync(string endpointUrl, string applicationName, CancellationToken ct)
    {
        ITelemetryContext telemetry = DefaultTelemetry.Create(builder => builder.SetMinimumLevel(LogLevel.None));
        var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = applicationName,
            ApplicationType = ApplicationType.Client
        };

        string pkiRoot = Path.Combine(AppContext.BaseDirectory, "pki");
        ApplicationConfiguration config = await application
            .Build($"urn:localhost:{applicationName}", $"uri:{applicationName}")
            .AsClient()
            .AddSecurityConfiguration(
                ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                    $"CN={applicationName}", CertificateStoreType.Directory, Path.Combine(pkiRoot, "own")),
                pkiRoot)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync(ct);
        await application.CheckApplicationInstanceCertificatesAsync(silent: true, lifeTimeInMonths: null, ct);

        EndpointDescription description =
            await CoreClientUtils.SelectEndpointAsync(config, endpointUrl, useSecurity: false, telemetry, ct)
            ?? throw new InvalidOperationException($"No OPC UA endpoint found at {endpointUrl}");
        var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(config));

        return await new DefaultSessionFactory(telemetry).CreateAsync(
            config, endpoint, updateBeforeConnect: false, sessionName: applicationName,
            sessionTimeout: 60_000, identity: new UserIdentity(), preferredLocales: default, ct);
    }
}
