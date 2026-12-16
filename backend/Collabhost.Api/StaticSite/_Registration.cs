namespace Collabhost.Api.StaticSite;

public static class StaticSiteRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddStaticSite(CollabhostFolders folders)
        {
            ArgumentNullException.ThrowIfNull(folders);

            services.AddSingleton<RuntimeConfigFileWriter>();

            // The folders Collabhost resolved at startup, handed to the static-site folder guard
            // as values so it protects what this process really uses.
            services.AddSingleton(folders);
            services.AddSingleton<ServeRootGuard>();

            return services;
        }
    }
}
