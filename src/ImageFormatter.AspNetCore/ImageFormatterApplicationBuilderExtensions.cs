using ImageFormatter.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.AspNetCore.Builder;

public static class ImageFormatterApplicationBuilderExtensions
{
    /// <summary>Handles every GET and HEAD request below a registered prefix. Place it before UseStaticFiles.</summary>
    /// <exception cref="InvalidOperationException">AddImageFormatter was not called, or an option is invalid.</exception>
    public static IApplicationBuilder UseImageFormatter(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.ApplicationServices.GetService<Settings>() == null)
        {
            throw new InvalidOperationException("Call builder.Services.AddImageFormatter() before UseImageFormatter().");
        }
        return app.UseMiddleware<ImageMiddleware>();
    }
}
