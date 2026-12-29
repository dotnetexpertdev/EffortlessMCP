using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SampleApi;

// A small API to try EffortlessMCP with: minimal API endpoints, one controller, and one endpoint that needs a sign-in.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddAuthentication("Demo").AddScheme<AuthenticationSchemeOptions, DemoKeyHandler>("Demo", null);
builder.Services.AddAuthorization();
builder.Services.AddSingleton<Store>();

builder.Services.AddEffortlessMcp();          // 1 of 2

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.MapGet("/api/products", (Store s, string? search) => s.Products.Where(p => search is null || p.Name.Contains(search, StringComparison.OrdinalIgnoreCase)))
    .WithName("ListProducts").WithSummary("Lists the products.").WithDescription("With 'search', only products whose name contains that text.");
app.MapGet("/api/products/{id:int}", (int id, Store s) => s.Products.FirstOrDefault(p => p.Id == id) is { } p ? Results.Ok(p) : Results.NotFound(new { message = $"There is no product {id}." }))
    .WithName("GetProduct").WithSummary("Shows one product.");
app.MapPost("/api/products", (NewProduct p, Store s) => { var made = new Product(s.Products.Max(x => x.Id) + 1, p.Name, p.Price); s.Products.Add(made); return Results.Created($"/api/products/{made.Id}", made); })
    .WithName("AddProduct").WithSummary("Adds a product.");
app.MapDelete("/api/products/{id:int}", (int id, Store s) => s.Products.RemoveAll(p => p.Id == id) > 0 ? Results.NoContent() : Results.NotFound())
    .WithName("DeleteProduct").WithSummary("Deletes a product.");
app.MapGet("/api/me", (ClaimsPrincipal user) => new { name = user.Identity!.Name })
    .WithName("WhoAmI").WithSummary("Says who is signed in.").RequireAuthorization();

app.MapEffortlessMcp();                       // 2 of 2

app.Run();

namespace SampleApi
{
    public sealed record Product(int Id, string Name, decimal Price);
    public sealed record NewProduct(string Name, decimal Price);
    public sealed record Order(int Id, string Customer, string Status, decimal Total);

    public sealed class Store
    {
        public List<Product> Products { get; } = [new(1, "Keyboard", 49.90m), new(2, "Mouse", 19.50m), new(3, "Monitor", 229m)];
        public List<Order> Orders { get; } = [new(100, "Asha", "open", 69.40m), new(101, "Ben", "shipped", 229m), new(102, "Chen", "open", 19.50m)];
    }

    [ApiController, Route("api/orders")]
    public sealed class OrdersController(Store store) : ControllerBase
    {
        [HttpGet, EndpointSummary("Lists the orders."), EndpointDescription("With 'status', only orders in that state: open or shipped.")]
        public IEnumerable<Order> List([FromQuery] string? status) => store.Orders.Where(o => status is null || o.Status == status);

        [HttpGet("{id:int}"), EndpointSummary("Shows one order.")]
        public ActionResult<Order> Get(int id) => store.Orders.FirstOrDefault(o => o.Id == id) is { } o ? o : NotFound();
    }

    /// <summary>Signs in whoever sends "Authorization: Bearer demo-key". Only for this sample.</summary>
    public sealed class DemoKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers.Authorization.ToString() == "Bearer demo-key"
            ? AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "demo-user")], Scheme.Name)), Scheme.Name))
            : AuthenticateResult.NoResult());
    }
}
