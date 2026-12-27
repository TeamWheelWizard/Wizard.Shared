using WheelWizard.MiiRendering.Services;

namespace WheelWizard.MiiRendering;

public static class MiiRenderingExtensions
{
    /// <summary>The host app registers its own <see cref="FaceLibrary.IMiiFaceLibrary"/>.</summary>
    public static IServiceCollection AddMiiRendering(this IServiceCollection services)
    {
        services.AddSingleton<IMiiNativeRenderer, NativeMiiRenderer>();
        return services;
    }
}
