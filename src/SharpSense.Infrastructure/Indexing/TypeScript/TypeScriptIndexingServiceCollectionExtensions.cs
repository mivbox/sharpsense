using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpSense.Application.Indexing.Abstractions;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal static class TypeScriptIndexingServiceCollectionExtensions
{
    internal static IServiceCollection AddTypeScriptIndexing(this IServiceCollection services)
    {
        services.TryAddScoped<TsConfigResolver>();
        services.TryAddScoped<TypeScriptProjectResolver>();
        services.TryAddScoped<TypeScriptSourceDiscoverer>();
        services.AddTransient<ITypeScriptExtractionPass, CodeNodeExtractionPass>();
        services.AddTransient<ITypeScriptExtractionPass, ImportDependencyPass>();
        services.AddTransient<ITypeScriptExtractionPass, TypeScriptSymbolReferencePass>();
        services.AddTransient<ITypeScriptExtractionPass, HttpEdgeExtractionPass>();
        services.AddTransient<ILanguageExtractor, TypeScriptLanguageExtractor>();

        return services;
    }
}
