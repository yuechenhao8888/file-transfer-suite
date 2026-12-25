using Microsoft.Extensions.DependencyInjection;

namespace ServerTransfer.Server;

public static class ServiceRegistration
{
    public static IServiceCollection AddServerTransfer(this IServiceCollection services, ServerOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton<StateStore>();
        services.AddSingleton<EventHub>();
        services.AddSingleton<SeatManager>();
        services.AddSingleton<EnrollmentService>();
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<TransferService>();
        services.AddHostedService<CleanupService>();
        services.AddHostedService<SeatVacancyCleanupService>();
        return services;
    }
}
