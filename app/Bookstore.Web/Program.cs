using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Targets;
using NLog.Web;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Step 1 – Configuration (migrated from ConfigurationSetup.ConfigureConfiguration)
// Read AWS SSM Parameter Store values at startup when the corresponding
// service switch is set to "aws" in appsettings.json / environment variables.
// ---------------------------------------------------------------------------
var rootPath = "/" + Constants.AppName;

if (builder.Configuration["Services/Database"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var req = new GetParameterRequest
    {
        Name = $"{rootPath}/Database/ConnectionStrings/BookstoreDatabaseConnection"
    };
    var resp = await ssmClient.GetParameterAsync(req);
    // Inject the retrieved connection string back into the in-memory config so
    // that all downstream code that reads IConfiguration sees it.
    builder.Configuration["ConnectionStrings:BookstoreDatabaseConnection"] =
        resp.Parameter.Value;
}

if (builder.Configuration["Services/Authentication"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var req = new GetParametersByPathRequest
    {
        Path = $"{rootPath}/Authentication/",
        Recursive = true
    };
    var resp = await ssmClient.GetParametersByPathAsync(req);
    foreach (var parameter in resp.Parameters)
    {
        // Strip the root prefix and map back to the flat key used in appsettings
        // e.g. /BobsUsedBooksClassic/Authentication/Cognito/LocalClientId
        //   -> Authentication/Cognito/LocalClientId
        var key = parameter.Name.Replace($"{rootPath}/", string.Empty);
        builder.Configuration[key] = parameter.Value;
    }
}

if (builder.Configuration["Services/FileService"] == "aws")
{
    using var ssmClient = new AmazonSimpleSystemsManagementClient();
    var req = new GetParametersByPathRequest
    {
        Path = $"{rootPath}/Files/",
        Recursive = true
    };
    var resp = await ssmClient.GetParametersByPathAsync(req);
    foreach (var parameter in resp.Parameters)
    {
        var key = parameter.Name.Replace($"{rootPath}/", string.Empty);
        builder.Configuration[key] = parameter.Value;
    }
}

// ---------------------------------------------------------------------------
// Step 2 – Logging (migrated from LoggingSetup.ConfigureLogging)
// Use NLog.Web.AspNetCore so that the NLog pipeline is wired into
// Microsoft.Extensions.Logging (builder.Logging).
// ---------------------------------------------------------------------------
builder.Logging.ClearProviders();

var loggingConfig = new LoggingConfiguration();
NLog.Targets.Target loggingTarget;

if (builder.Configuration["Services/LoggingService"] == "aws")
{
    loggingTarget = new AWSTarget { LogGroup = Constants.AppName };
}
else
{
    loggingTarget = new DebuggerTarget("debugger");
}

loggingConfig.AddTarget("app", loggingTarget);
loggingConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = loggingConfig;

builder.Host.UseNLog();

// ---------------------------------------------------------------------------
// Step 3 – Autofac as the DI container
// (migrated from DependencyInjectionSetup.ConfigureDependencyInjection)
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    // Domain services
    containerBuilder.RegisterType<BookService>().As<IBookService>();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    containerBuilder.RegisterType<OfferService>().As<IOfferService>();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // EF DbContext – connection string sourced from IConfiguration
    var connectionString =
        builder.Configuration.GetConnectionString("BookstoreDatabaseConnection")
        ?? builder.Configuration["ConnectionStrings:BookstoreDatabaseConnection"];
    containerBuilder.RegisterType<ApplicationDbContext>()
        .WithParameter("connectionString", connectionString)
        .InstancePerLifetimeScope();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
    containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    // Generic paginated list
    containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
        .As(typeof(IPaginatedList<>))
        .InstancePerLifetimeScope();

    // File service – conditional on Services/FileService setting
    if (builder.Configuration["Services/FileService"] == "aws")
    {
        containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
        containerBuilder.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        // In .NET 8 the web-root folder (wwwroot) is used for static content.
        var webRootPath = builder.Environment.WebRootPath
                          ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
        containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
    }

    // Image-validation service – conditional on Services/ImageValidationService setting
    if (builder.Configuration["Services/ImageValidationService"] == "aws")
    {
        containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }

    // Local authentication middleware (only needed when not using Cognito)
    if (builder.Configuration["Services/Authentication"] != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
    }
});

// ---------------------------------------------------------------------------
// Step 4 – MVC / Razor Views
// (migrated from RouteConfig + FilterConfig)
// Global filters: HandleErrorAttribute equivalent is UseExceptionHandler below;
// AuthorizeAttribute is added as a global MVC filter so every action requires
// an authenticated user by default (same as FilterConfig.RegisterGlobalFilters).
// ---------------------------------------------------------------------------
builder.Services.AddControllersWithViews(options =>
{
    // Replicate FilterConfig: authorize all actions by default
    options.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()));
});

builder.Services.AddRazorPages();
builder.Services.AddHttpContextAccessor();

// ---------------------------------------------------------------------------
// Step 5 – Authentication
// (migrated from AuthenticationSetup / AuthenticationConfig.ConfigureAuthentication)
// ---------------------------------------------------------------------------
if (builder.Configuration["Services/Authentication"] == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie()
        .AddOpenIdConnect(options =>
        {
            options.ClientId = builder.Configuration["Authentication/Cognito/LocalClientId"];
            options.MetadataAddress =
                builder.Configuration["Authentication/Cognito/MetadataAddress"];
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce     = true;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.SaveTokens        = true;
            options.UseTokenLifetime  = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };
            options.CallbackPath = "/signin-oidc";

            // Replicate the redirect-URI logic from the OWIN Notifications
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = ctx =>
                {
                    var returnUrl =
                        $"{ctx.Request.Scheme}://{ctx.Request.Host}/signin-oidc";
                    ctx.ProtocolMessage.RedirectUri = returnUrl;
                    return Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = ctx =>
                {
                    var returnUrl =
                        $"{ctx.Request.Scheme}://{ctx.Request.Host}/signin-oidc";
                    ctx.TokenEndpointRequest!.RedirectUri = returnUrl;
                    return Task.CompletedTask;
                },
                OnTokenValidated = async ctx =>
                {
                    // Persist / update the customer record upon successful sign-in
                    var customerService =
                        ctx.HttpContext.RequestServices.GetRequiredService<ICustomerService>();

                    var identity = (ClaimsIdentity)ctx.Principal!.Identity!;

                    var dto = new CreateOrUpdateCustomerDto(
                        identity.FindFirst(c => c.Type.Contains("nameidentifier"))?.Value
                            ?? identity.FindFirst("sub")?.Value
                            ?? string.Empty,
                        identity.Name ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("givenname"))?.Value
                            ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("surname"))?.Value
                            ?? string.Empty);

                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local (development) authentication: cookie only; the
    // LocalAuthenticationMiddleware injects a fixed ClaimsPrincipal.
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie();
}

// ---------------------------------------------------------------------------
// Build the application
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// Step 6 – Exception handling
// (migrated from Global.asax Application_Error + FilterConfig HandleErrorAttribute)
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    // Replicate Application_Error NLog logging + HandleErrorAttribute behaviour
    app.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            var exceptionFeature =
                context.Features
                       .Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();

            if (exceptionFeature?.Error is not null)
            {
                var logger = LogManager.GetCurrentClassLogger();
                logger.Error(exceptionFeature.Error);
            }

            context.Response.Redirect("/Home/Error");
            await Task.CompletedTask;
        });
    });
    app.UseHsts();
}

// ---------------------------------------------------------------------------
// Step 7 – Middleware pipeline
// (migrated from Startup.cs Configure, RouteConfig, OWIN pipeline)
// ---------------------------------------------------------------------------
app.UseHttpsRedirection();

// Serve static files from wwwroot (replaces BundleConfig / Script/Style bundles)
app.UseStaticFiles();

app.UseRouting();

// Authentication must come before Authorization
app.UseAuthentication();

// For local (non-AWS) auth inject the LocalAuthenticationMiddleware so that
// a fixed ClaimsPrincipal is set before the authorization middleware runs.
if (app.Configuration["Services/Authentication"] != "aws")
{
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

app.UseAuthorization();

// ---------------------------------------------------------------------------
// Step 8 – Routing / Endpoints
// (migrated from RouteConfig.RegisterRoutes + AdminAreaRegistration)
// ---------------------------------------------------------------------------
app.MapControllerRoute(
    name: "Admin_default",
    pattern: "Admin/{controller=Home}/{action=Index}/{id?}",
    defaults: new { area = "Admin" }
).RequireAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}"
);

app.Run();
