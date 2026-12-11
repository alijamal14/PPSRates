using LiveExchangeRates.Middleware;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Implementations;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;

var builder = WebApplication.CreateBuilder(args);

// Configuration
builder.Services.Configure<LiveRatesDatabaseOptions>(
    builder.Configuration.GetSection(LiveRatesDatabaseOptions.SectionName));

// Presentation layer (MVC Controllers + OpenAPI)
builder.Services.AddControllers();
builder.Services.AddOpenApi();

// Data layer (Repository Pattern)
builder.Services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
builder.Services.AddScoped<ILiveRatesRepository, SqlLiveRatesRepository>();

// Business logic layer (Services)
builder.Services.AddScoped<ILiveRatesService, LiveRatesService>();

var app = builder.Build();

app.UseMiddleware<ExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "LiveExchangeRates API v1");
    });
}
else
{
    app.UseHttpsRedirection();
}

app.UseAuthorization();

app.MapControllers();

app.Run();

// Expose Program class for integration testing if needed.
public partial class Program;
