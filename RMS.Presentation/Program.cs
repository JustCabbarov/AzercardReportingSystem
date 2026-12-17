using Application.Profiles;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Presentation.ExceptionHandler;
using RMS.Application.Exceptions;
using RMS.Application.Extensions;
using RMS.Application.Services.System;

using RMS.Domain.Entities;
using RMS.Persitence.Data;
using RMS.Persitence.Extensions;
using RMS.Presentation.BackgroundServices;
using RMS.Presentation.Caching;
using RMS.Presentation.ExceptionHandler;
using RMS.Presentation.Middleware;
using Serilog;
using System.IO.Compression;
using System.Text;

namespace RMS.Presentation
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            RMS.Persitence.Repositories.Oracle.OracleConnectionFactory.Configure(builder.Configuration);

            var connectionString = builder.Configuration.GetConnectionString("PostgreSqlConnection");

            // LOGGING
            Log.Logger = new LoggerConfiguration()
                .ReadFrom.Configuration(builder.Configuration)
                .Enrich.FromLogContext()
                .CreateLogger();

            builder.Host.UseSerilog();

            // DATABASE
            builder.Services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(connectionString));

            // LAYERS
            builder.Services.AddApplicationServices();
            builder.Services.AddRepositories();

            // CONTROLLERS
            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();

            // RESPONSE COMPRESSION (Brotli + Gzip for large analytics & map JSON payloads)
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.Providers.Add<BrotliCompressionProvider>();
                options.Providers.Add<GzipCompressionProvider>();
            });
            builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
            {
                options.Level = CompressionLevel.Fastest;
            });
            builder.Services.Configure<GzipCompressionProviderOptions>(options =>
            {
                options.Level = CompressionLevel.Fastest;
            });

            // IN-MEMORY OUTPUT CACHE (Oracle BI queries, 600M-row optimization)
            var cacheSection = builder.Configuration.GetSection(InMemoryCacheOptions.SectionName);
            var cacheConfig = cacheSection.Get<InMemoryCacheOptions>() ?? new InMemoryCacheOptions();
            var rawKillSwitch = builder.Configuration["CACHE_ENABLED"]
                ?? Environment.GetEnvironmentVariable("CACHE_ENABLED");
            if (!string.IsNullOrWhiteSpace(rawKillSwitch))
            {
                cacheConfig.Enabled = rawKillSwitch.Trim().ToLowerInvariant()
                    is not ("false" or "0" or "off" or "no");
            }
            RMS.Persitence.Repositories.Oracle.OracleRepositoryBase.StaticCacheEnabled = cacheConfig.Enabled;

            var cacheStats = new CacheStatsTracker();

            builder.Services.Configure<InMemoryCacheOptions>(opts =>
            {
                cacheSection.Bind(opts);
                opts.Enabled = cacheConfig.Enabled;
            });
            builder.Services.AddSingleton(cacheStats);
            builder.Services.AddSingleton<OracleCacheWarmupService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<OracleCacheWarmupService>());
            builder.Services.AddOutputCache(options =>
            {
                options.SizeLimit = Math.Max(64L, cacheConfig.SizeLimitMb) * 1024L * 1024L;
                options.MaximumBodySize = Math.Max(4L, cacheConfig.MaximumBodySizeMb) * 1024L * 1024L;
                options.DefaultExpirationTimeSpan = TimeSpan.FromMinutes(Math.Max(1, cacheConfig.DefaultExpirationMinutes));
                options.AddBasePolicy(new OracleOutputCachePolicy(cacheConfig, cacheStats));
            });

            // IDENTITY
            builder.Services.AddIdentity<AppUser, AppRole>(options =>
            {
                options.Password.RequiredLength = 8;
                options.Password.RequireDigit = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
            
            Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

            // JWT
            builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(opt =>
            {
                opt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = builder.Configuration["JwtSettings:Issuer"],
                    ValidAudience = builder.Configuration["JwtSettings:Audience"],
                    IssuerSigningKey = new SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(builder.Configuration["JwtSettings:SecretKey"]))
                };
            });

            // SWAGGER
            builder.Services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "Task Management API", Version = "v1" });

                c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = SecuritySchemeType.Http,
                    Scheme = "Bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description = "Bearer {token}"
                });

                c.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            }
                        },
                        Array.Empty<string>()
                    }
                });
            });

            builder.Services.Configure<JwtOption>(builder.Configuration.GetSection("JwtOption"));

            // AUTOMAPPER
            builder.Services.AddAutoMapper(m => m.AddProfile(new CustomProfile()));

            builder.Services.AddExceptionHandler<NullExceptionHandler>();
            builder.Services.AddExceptionHandler<NotFoundExceptionHandler>();
            builder.Services.AddExceptionHandler<UnauthorizedExceptionHandler>();

            builder.Services.AddExceptionHandler<InvalidCredentialsExceptionHandler>();

            builder.Services.AddExceptionHandler<GlobalExceptionHandler>(); // ?n sona
            builder.Services.AddProblemDetails();
            builder.Services.AddCors(options =>
            {
                options.AddPolicy("cors",
                    policy =>
                    {
                        policy.AllowAnyOrigin()
                              .AllowAnyHeader()
                              .AllowAnyMethod();
                    });
            });

            var app = builder.Build();

            app.Services
                .GetRequiredService<RMS.Application.Caching.IInMemoryCacheService>()
                .RegisterClearHook(RMS.Persitence.Repositories.Oracle.OracleRepositoryBase.ClearAllStaticCaches);

            RMS.Persitence.Repositories.Oracle.OracleConnectionFactory.TelemetryLogger =
                static (isWarning, message) =>
                {
                    if (isWarning) Log.Warning("{OracleTelemetry}", message);
                    else Log.Information("{OracleTelemetry}", message);
                };

            app.UseMiddleware<RequestTimingMiddleware>();

            app.UseExceptionHandler();

            // Read-only HEAD -> GET bridge only for GET endpoints (Stream.Null discards body, auth & POST/PUT/DELETE unaffected).
            app.Use(async (context, next) =>
            {
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await next();
                    return;
                }

                var originalBody = context.Response.Body;
                context.Request.Method = HttpMethods.Get;
                context.Response.Body = Stream.Null;
                try
                {
                    await next();
                }
                finally
                {
                    context.Request.Method = HttpMethods.Head;
                    context.Response.Body = originalBody;
                }
            });

            app.UseSwagger();
            app.UseSwaggerUI();

            app.UseRouting();

            app.UseCors("cors");
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseResponseCompression();

            if (!cacheConfig.Enabled)
            {
                app.Use(async (context, next) =>
                {
                    if (context.Request.Path.StartsWithSegments("/api") &&
                        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
                    {
                        context.Response.OnStarting(() =>
                        {
                            if (!context.Response.Headers.ContainsKey("X-Cache"))
                                context.Response.Headers["X-Cache"] = "BYPASS";
                            if (!context.Response.Headers.ContainsKey("Cache-Control"))
                                context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                            return Task.CompletedTask;
                        });
                    }
                    await next();
                });
            }

            app.UseOutputCache();

            app.MapControllers();

            Log.Information(
                "Cache kill-switch status: CACHE_ENABLED={Enabled} (OutputCache={OutputCache}, MemoryCache={MemoryCache}, StaticRepoCache={StaticRepoCache}, Warmup={Warmup})",
                cacheConfig.Enabled,
                cacheConfig.Enabled,
                cacheConfig.Enabled,
                RMS.Persitence.Repositories.Oracle.OracleRepositoryBase.StaticCacheEnabled,
                cacheConfig.Enabled && cacheConfig.WarmupOnStartup);

            app.Run();
        }
    }
}
