using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Dastarkhwan.EmailTemplates;

internal sealed class RazorEmailTemplateRenderer : IEmailTemplateRenderer
{
    private const string VerificationView = "/Views/EmailTemplates/Verification.cshtml";
    private const string PasswordResetView = "/Views/EmailTemplates/PasswordReset.cshtml";

    private readonly IRazorViewEngine _viewEngine;
    private readonly ITempDataProvider _tempDataProvider;
    private readonly IModelMetadataProvider _metadataProvider;
    private readonly IServiceProvider _services;

    public RazorEmailTemplateRenderer(
        IRazorViewEngine viewEngine,
        ITempDataProvider tempDataProvider,
        IModelMetadataProvider metadataProvider,
        IServiceProvider services)
    {
        _viewEngine = viewEngine;
        _tempDataProvider = tempDataProvider;
        _metadataProvider = metadataProvider;
        _services = services;
    }

    public Task<string> RenderVerificationAsync(
        EmailVerificationTemplateModel model,
        CancellationToken cancellationToken = default)
        => RenderAsync(VerificationView, model, cancellationToken);

    public Task<string> RenderPasswordResetAsync(
        PasswordResetTemplateModel model,
        CancellationToken cancellationToken = default)
        => RenderAsync(PasswordResetView, model, cancellationToken);

    private async Task<string> RenderAsync<TModel>(
        string viewPath,
        TModel model,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var httpContext = new DefaultHttpContext { RequestServices = _services };
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var viewResult = _viewEngine.GetView(executingFilePath: null, viewPath, isMainPage: true);
        if (!viewResult.Success)
            throw new InvalidOperationException(
                $"Email Razor view '{viewPath}' could not be found: " +
                string.Join("; ", viewResult.SearchedLocations ?? Array.Empty<string>()));

        var viewData = new ViewDataDictionary<TModel>(_metadataProvider, new ModelStateDictionary())
        {
            Model = model
        };
        using var writer = new StringWriter();
        var viewContext = new ViewContext(
            actionContext,
            viewResult.View,
            viewData,
            new TempDataDictionary(httpContext, _tempDataProvider),
            writer,
            new HtmlHelperOptions());

        await viewResult.View.RenderAsync(viewContext);
        return writer.ToString();
    }
}
