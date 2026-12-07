using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dastarkhwan.EmailTemplates;

public static class EmailTemplateServiceCollectionExtensions
{
    /// <summary>Registers MVC's compiled Razor views and the email template renderer.</summary>
    public static IServiceCollection AddEmailTemplates(this IServiceCollection services)
    {
        services.AddControllersWithViews()
            .AddApplicationPart(typeof(EmailTemplateServiceCollectionExtensions).Assembly);
        services.TryAddScoped<IEmailTemplateRenderer, RazorEmailTemplateRenderer>();
        return services;
    }
}
