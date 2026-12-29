using EffortlessMCP.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

// The two classes are in Microsoft's namespaces on purpose: every Program.cs has these namespaces in scope,
// so the methods appear without a "using" line.

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Adds EffortlessMCP to an application.</summary>
    public static class EffortlessMcpServiceExtensions
    {
        /// <summary>
        /// Makes the API endpoints of this application available as MCP tools. Call <c>app.MapEffortlessMcp()</c> as well.
        /// If nothing is chosen, every endpoint that reads (GET) becomes a tool, and none that changes data.
        /// </summary>
        public static IServiceCollection AddEffortlessMcp(this IServiceCollection services, Action<EffortlessMcpOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            // 1. The settings: first from the configuration (appsettings.json), then from the caller's code.
            services.AddOptions<EffortlessMcpOptions>().BindConfiguration(EffortlessMcpOptions.Section);
            if (configure is not null)
            {
                services.Configure(configure);
            }

            // 2. What the package needs from ASP.NET Core: the description of every endpoint, and access to the current request.
            services.AddEndpointsApiExplorer();
            services.AddHttpContextAccessor();

            // 3. The parts of the package. "TryAdd" does nothing when the part is there already, so a second call does no harm.
            services.TryAddSingleton<AppPipeline>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, PipelineFilter>());
            services.TryAddSingleton<ToolCatalogue>();
            services.TryAddSingleton<ApiInvoker>();

            // 4. The official MCP server, with our answers to its three questions.
            services.AddOptions<McpServerOptions>().Configure<IOptions<EffortlessMcpOptions>>(McpHandlers.DescribeServer);
            services.AddMcpServer()
                .WithHttpTransport(WithoutSessions)
                .WithListToolsHandler(McpHandlers.ListTools)
                .WithCallToolHandler(McpHandlers.CallTool);

            return services;
        }

        /// <summary>
        /// No sessions: every request stands alone, so the application can run on several servers.
        /// The two versions of the MCP SDK spell this setting differently.
        /// </summary>
        private static void WithoutSessions(HttpServerTransportOptions transport)
        {
#if NET10_0_OR_GREATER
            transport.SessionMode = HttpServerSessionMode.Stateless;
#else
            transport.Stateless = true;
#endif
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    using Microsoft.Extensions.DependencyInjection;

    /// <summary>Serves the MCP endpoint of EffortlessMCP, and marks endpoints as tools.</summary>
    public static class EffortlessMcpEndpointExtensions
    {
        /// <summary>
        /// Serves the MCP endpoint, at /mcp unless the settings name another path. The result can take the usual endpoint settings,
        /// for example <c>.RequireAuthorization()</c>. In the Development environment, it also serves the page /mcp/tools,
        /// on which the tools are chosen.
        /// </summary>
        public static IEndpointConventionBuilder MapEffortlessMcp(this IEndpointRouteBuilder endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoints);

            var options = endpoints.ServiceProvider.GetRequiredService<IOptions<EffortlessMcpOptions>>().Value;
            var environment = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();

            // The MCP endpoint itself, from the official SDK.
            var mcp = endpoints.MapMcp(options.Path);

            // The page exists only on a developer's computer.
            if (options.ToolsPage && environment.IsDevelopment())
            {
                ToolsPage.Map(endpoints, options.Path.TrimEnd('/') + "/tools");
            }

            return mcp;
        }

        /// <summary>
        /// Makes this endpoint, or every endpoint of this group, an MCP tool, also one that changes data.
        /// On a controller, use <c>[McpTool]</c>.
        /// </summary>
        public static TBuilder AsMcpTool<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
        {
            ArgumentNullException.ThrowIfNull(builder);
            return builder.WithMetadata(new McpToolAttribute());
        }

        /// <summary>Keeps this endpoint, or every endpoint of this group, from being an MCP tool. On a controller, use <c>[McpIgnore]</c>.</summary>
        public static TBuilder ExcludeFromMcp<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
        {
            ArgumentNullException.ThrowIfNull(builder);
            return builder.WithMetadata(new McpIgnoreAttribute());
        }
    }
}
