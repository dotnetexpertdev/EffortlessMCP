using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace EffortlessMCP.AspNetCore;

/// <summary>
/// Holds the application's request pipeline: the chain that every request runs through
/// (authentication, authorization, routing, the endpoint). Whoever calls <see cref="Run"/> sends a request through the application.
/// </summary>
internal sealed class AppPipeline
{
    public RequestDelegate? Run { get; set; }
}

/// <summary>
/// Gets hold of the pipeline when the application starts. ASP.NET Core runs a start-up filter before the Use... lines of Program.cs,
/// so the middleware that this filter adds is the first link of the chain.
/// </summary>
internal sealed class PipelineFilter(AppPipeline pipeline) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            // "rest" is every link after this one: the whole application.
            // It is remembered, and returned unchanged, so this link adds nothing to ordinary requests.
            app.Use(rest =>
            {
                pipeline.Run = rest;
                return rest;
            });

            // Now the Use... lines of Program.cs.
            next(app);
        };
    }
}
