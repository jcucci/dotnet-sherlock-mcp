using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.AspNetCore.Mvc
{
    public abstract class ControllerBase
    {
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ControllerAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ApiControllerAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = true)]
    public sealed class NonControllerAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class NonActionAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ActionNameAttribute(string name) : Attribute
    {
        public string Name { get; } = name;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
    public sealed class AreaAttribute(string areaName) : Attribute
    {
        public string RouteValue { get; } = areaName;
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public sealed class RouteAttribute(string template) : Attribute
    {
        public string Template { get; } = template;
    }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class HttpGetAttribute : Attribute
    {
        public HttpGetAttribute() { }
        public HttpGetAttribute(string template) => Template = template;
        public string? Template { get; }
    }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class HttpPostAttribute : Attribute
    {
        public HttpPostAttribute() { }
        public HttpPostAttribute(string template) => Template = template;
        public string? Template { get; }
    }
}

namespace Microsoft.AspNetCore.MvcExtensions
{
    using Microsoft.AspNetCore.Mvc;

    public abstract class SharedExtensionControllerBase : ControllerBase
    {
        [HttpGet("ping")]
        public string PingExtension() => "pong";
    }
}

namespace Microsoft.AspNetCore.Routing
{
    public interface IEndpointRouteBuilder
    {
    }
}

namespace Microsoft.AspNetCore.Builder
{
    using Microsoft.AspNetCore.Routing;

    public static class EndpointRouteBuilderExtensions
    {
        public static IEndpointRouteBuilder MapGet(this IEndpointRouteBuilder endpoints, string pattern, Delegate handler) => endpoints;
        public static IEndpointRouteBuilder MapPost(this IEndpointRouteBuilder endpoints, string pattern, Delegate handler) => endpoints;
        public static IEndpointRouteBuilder MapMethods(this IEndpointRouteBuilder endpoints, string pattern, IEnumerable<string> httpMethods, Delegate handler) => endpoints;
        public static IEndpointRouteBuilder MapGroup(this IEndpointRouteBuilder endpoints, string prefix) => endpoints;
        public static IEndpointRouteBuilder MapFallback(this IEndpointRouteBuilder endpoints, Delegate handler) => endpoints;
        public static IEndpointRouteBuilder MapFallback(this IEndpointRouteBuilder endpoints, string pattern, Delegate handler) => endpoints;
        public static IEndpointRouteBuilder WithName(this IEndpointRouteBuilder endpoints, string name) => endpoints;
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    // Deliberately placed in Microsoft.Extensions.DependencyInjection to verify arbitrary user
    // extension classes with AddSingleton/AddScoped names are not matched as official DI registrations.
    public static class CustomUserDiExtensions
    {
        public static IServiceCollection AddSingleton<TService>(this IServiceCollection services, string customTag) => services;
    }
}

namespace Microsoft.EntityFrameworkCore
{
    public class DbContext
    {
    }

    public class DbSet<TEntity> where TEntity : class
    {
    }
}

namespace MediatR
{
    public interface IRequest<out TResponse>
    {
    }

    public interface INotification
    {
    }

    public interface IRequestHandler<in TRequest, TResponse> where TRequest : IRequest<TResponse>
    {
        Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
    }

    public interface INotificationHandler<in TNotification> where TNotification : INotification
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }
}

namespace Mediator
{
    public interface ICommand { }
    public interface ICommand<out TResponse> { }
    public interface IQuery<out TResponse> { }
    public interface IStreamCommand<out TResponse> { }
    public interface IStreamQuery<out TResponse> { }

    public interface ICommandHandler<in TCommand> where TCommand : ICommand
    {
        ValueTask Handle(TCommand command, CancellationToken cancellationToken);
    }

    public interface ICommandHandler<in TCommand, TResponse> where TCommand : ICommand<TResponse>
    {
        ValueTask<TResponse> Handle(TCommand command, CancellationToken cancellationToken);
    }

    public interface IQueryHandler<in TQuery, TResponse> where TQuery : IQuery<TResponse>
    {
        ValueTask<TResponse> Handle(TQuery query, CancellationToken cancellationToken);
    }

    public interface IStreamCommandHandler<in TCommand, out TResponse> where TCommand : IStreamCommand<TResponse>
    {
        IAsyncEnumerable<TResponse> Handle(TCommand command, CancellationToken cancellationToken);
    }

    public interface IStreamQueryHandler<in TQuery, out TResponse> where TQuery : IStreamQuery<TResponse>
    {
        IAsyncEnumerable<TResponse> Handle(TQuery query, CancellationToken cancellationToken);
    }

    public interface IStreamPipelineBehavior<TMessage, TResponse>
    {
    }
}

namespace Sherlock.MCP.Tests.FrameworkPatternFixtures
{
    using MediatR;
    using Mediator;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Mvc;
    using Microsoft.AspNetCore.Routing;
    using Microsoft.EntityFrameworkCore;

    [ApiController]
    [Route("api/[controller]")]
    public class OrdersController : ControllerBase
    {
        [HttpGet]
        public string[] List() => [];

        [HttpGet("{id}")]
        public string Get(int id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        [HttpPost]
        public Task CreateAsync() => Task.CompletedTask;

        [HttpGet("/health")]
        public string Health() => "ok";

        [NonAction]
        public void Helper() { }
    }

    public class PlainService
    {
        public void Index() { }
    }

    public class PocoHealthController
    {
        [HttpGet("/poco-health")]
        public string Ping() => "pong";
    }

    [Route("api/[controller]")]
    public class PocoMixedcontroller
    {
        [HttpGet]
        public string Status() => "ok";
    }

    [Route("ext/[controller]")]
    public sealed class DerivedExtensionController : Microsoft.AspNetCore.MvcExtensions.SharedExtensionControllerBase
    {
    }

    public abstract class MiddleNewSlotController : BaseActionsController
    {
        public new virtual string HiddenHelper() => "visible-again";
    }

    [Route("newslot/[controller]")]
    public sealed class DerivedNewSlotController : MiddleNewSlotController
    {
        [HttpGet]
        public override string HiddenHelper() => "override-visible";
    }

    [NonController]
    public abstract class NonControllerBase : ControllerBase
    {
        [HttpGet("/never")]
        public string Never() => "no";
    }

    public class InheritedNonController : NonControllerBase
    {
        [HttpGet("/still-never")]
        public string StillNever() => "no";
    }

    public abstract class BaseActionsController : ControllerBase
    {
        [NonAction]
        public virtual string HiddenHelper() => "hidden";
    }

    [Area("Admin")]
    [Route("~/[area]/[controller]/[action]")]
    public sealed class AdminUsersController : BaseActionsController, IDisposable
    {
        [HttpGet]
        [ActionName("list")]
        public string FetchAllAsync() => "all";

        [HttpGet("details")]
        [Route("legacy-details")]
        public string Details() => "details";

        public override string HiddenHelper() => "still-hidden";

        public void Dispose() { }
    }

    public static class EndpointMappings
    {
        public static void Map(IEndpointRouteBuilder app)
        {
            app.MapGet("/widgets", () => "all").WithName("ListWidgets");
            app.MapPost("/widgets", WidgetHandlers.Create);
            app.MapMethods("/widgets/{id}", ["PUT", "PATCH"], WidgetHandlers.Update);
            app.MapGroup("/admin");
        }

        public static void MapEdgeCases(IEndpointRouteBuilder app, IEnumerable<string> dynamicVerbs)
        {
            var unrelated = "not-a-route";
            _ = unrelated.Length;
            app.MapGet("/after-string", WidgetHandlers.Create);

            var anotherUnrelated = "also-not-a-route";
            _ = anotherUnrelated;
            app.MapMethods("/methods-after-string", ["PUT", "PATCH"], WidgetHandlers.Update);

            var beforeVarVerbs = "noise";
            _ = beforeVarVerbs;
            app.MapMethods("/methods-var-verbs", dynamicVerbs, WidgetHandlers.Update);

            var beforeFallback = "fallback-noise";
            _ = beforeFallback;
            app.MapFallback(WidgetHandlers.Create);

            Func<string> staleHandler = WidgetHandlers.Create;
            _ = staleHandler;
            app.MapGroup("/clean-group");

            app.MapGet("/local-fn", GetUsers);

            app.MapGet("/cross-asm", CrossAsmTarget);

            static string GetUsers() => "users";
        }

        private static int CrossAsmTarget(string s) => s.Length;

        public static void MapWithExternalHandler(IEndpointRouteBuilder app)
        {
            app.MapGet("/external-handler", Environment.Exit);
        }

        public static async Task MapAsync(IEndpointRouteBuilder app)
        {
            await Task.Yield();
            app.MapGet("/from-async-method", WidgetHandlers.Create);

            Func<Task> register = async () =>
            {
                await Task.Yield();
                app.MapGet("/from-async-lambda", WidgetHandlers.Create);
            };
            await register();
        }

        public static void MapInCatch(IEndpointRouteBuilder app)
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
                app.MapGet("/in-catch", () => "recovered");
            }
        }
    }

    public static class WidgetHandlers
    {
        public static string Create() => "created";
        public static string Update(int id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public interface IWidgetRepository
    {
    }

    public sealed class WidgetRepository : IWidgetRepository
    {
    }

    public interface IClock
    {
    }

    public sealed class SystemClock : IClock
    {
    }

    public interface IAuditSink
    {
    }

    public sealed class AuditSink : IAuditSink
    {
    }

    public sealed class TypeTakingSink(Type ignored) : IAuditSink
    {
        public Type Ignored { get; } = ignored;
    }

    public sealed class WidgetKey
    {
    }

    public sealed class WidgetOptions
    {
    }

    public interface IGenericRepo<TEntity>
    {
    }

    public sealed class GenericRepo<TEntity> : IGenericRepo<TEntity>
    {
    }

    public sealed class SampleHostedWorker : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public static class WidgetServiceRegistrations
    {
        public static IServiceCollection AddWidgets(this IServiceCollection services)
        {
            services.AddScoped<IWidgetRepository, WidgetRepository>();
            services.TryAddSingleton<IClock, SystemClock>();
#pragma warning disable CA2263
            services.AddTransient(typeof(IAuditSink), typeof(AuditSink));
#pragma warning restore CA2263
            services.AddSingleton<WidgetOptions>(_ => new WidgetOptions());
            services.AddKeyedScoped<IWidgetRepository, WidgetRepository>("archive");
            return services;
        }

        public static IServiceCollection AddEdgeCaseServices(this IServiceCollection services)
        {
            services.AddHostedService<SampleHostedWorker>();
            services.AddHostedService<SampleHostedWorker>(_ => new SampleHostedWorker());

#pragma warning disable CA2263
            services.AddKeyedSingleton(typeof(IWidgetRepository), typeof(WidgetKey), typeof(WidgetRepository));
            services.AddKeyedSingleton(typeof(IClock), typeof(WidgetKey), new SystemClock());
            services.AddSingleton(typeof(IAuditSink), new TypeTakingSink(typeof(WidgetKey)));
#pragma warning restore CA2263

            services.Add(new ServiceDescriptor(typeof(IClock), typeof(SystemClock), ServiceLifetime.Scoped));
            services.Add(new ServiceDescriptor(typeof(IWidgetRepository), typeof(WidgetKey), typeof(WidgetRepository), ServiceLifetime.Transient));
            services.Add(new ServiceDescriptor(typeof(WidgetOptions), new WidgetOptions()));
            services.Add(new ServiceDescriptor(typeof(WidgetOptions), typeof(WidgetKey), new WidgetOptions()));
            services.TryAddEnumerable(new ServiceDescriptor(typeof(IAuditSink), typeof(AuditSink), ServiceLifetime.Singleton));
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IWidgetRepository, WidgetRepository>());
            services.TryAddEnumerable([ServiceDescriptor.Transient<IClock, SystemClock>()]);
            services.Add(ServiceDescriptor.Describe(typeof(IAuditSink), typeof(AuditSink), ServiceLifetime.Scoped));
            services.Add(ServiceDescriptor.DescribeKeyed(typeof(IAuditSink), typeof(WidgetKey), typeof(AuditSink), ServiceLifetime.Transient));

            services.AddSingleton<WidgetOptions>("custom-ignored-extension");
            return services;
        }

        public static IServiceCollection AddGenericPair<TService, TImpl>(this IServiceCollection services)
            where TService : class
            where TImpl : class, TService
        {
            services.AddScoped<TService, TImpl>();
            return services;
        }

        public static IServiceCollection AddGenericRepo<TEntity>(this IServiceCollection services)
        {
            services.AddScoped<IGenericRepo<TEntity>, GenericRepo<TEntity>>();
            return services;
        }
    }

    public class Widget
    {
    }

    public class SpecialWidget : Widget
    {
    }

    public class Gadget
    {
    }

    public class AuditRecord
    {
    }

    public class ShopContext : DbContext
    {
        public DbSet<Widget> Widgets { get; set; } = new();
        public DbSet<Gadget> Gadgets { get; set; } = new();
        internal DbSet<AuditRecord> Audits { get; set; } = new();
        public string Name { get; set; } = "";
    }

    public class ArchiveContext : ShopContext
    {
    }

    public class ShadowingContext : ShopContext
    {
        public new DbSet<SpecialWidget> Widgets { get; set; } = new();
    }

    public record GetWidget(int Id) : IRequest<Widget>;

    public record WidgetCreated(int Id) : INotification;

    public record CreateWidget(string Name) : ICommand;

    public record CreateWidgetWithId(string Name) : ICommand<int>;

    public record FindWidget(int Id) : IQuery<Widget>;

    public record StreamWidgets : IStreamCommand<Widget>;

    public record StreamWidgetQuery : IStreamQuery<Widget>;

    public class GetWidgetHandler : IRequestHandler<GetWidget, Widget>
    {
        public Task<Widget> Handle(GetWidget request, CancellationToken cancellationToken) => Task.FromResult(new Widget());
    }

    public class WidgetCreatedHandler : INotificationHandler<WidgetCreated>
    {
        public Task Handle(WidgetCreated notification, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public abstract class AbstractWidgetHandler : INotificationHandler<WidgetCreated>
    {
        public abstract Task Handle(WidgetCreated notification, CancellationToken cancellationToken);
    }

    public readonly struct CreateWidgetStructHandler : ICommandHandler<CreateWidget>
    {
        public ValueTask Handle(CreateWidget command, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    public sealed class CreateWidgetWithIdHandler : ICommandHandler<CreateWidgetWithId, int>
    {
        public ValueTask<int> Handle(CreateWidgetWithId command, CancellationToken cancellationToken) => ValueTask.FromResult(1);
    }

    public sealed class FindWidgetHandler : IQueryHandler<FindWidget, Widget>
    {
        public ValueTask<Widget> Handle(FindWidget query, CancellationToken cancellationToken) => ValueTask.FromResult(new Widget());
    }

    public sealed class StreamWidgetsHandler : IStreamCommandHandler<StreamWidgets, Widget>
    {
        public IAsyncEnumerable<Widget> Handle(StreamWidgets command, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    public sealed class StreamWidgetQueryHandler : IStreamQueryHandler<StreamWidgetQuery, Widget>
    {
        public IAsyncEnumerable<Widget> Handle(StreamWidgetQuery query, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    public sealed class StreamWidgetPipeline : IStreamPipelineBehavior<StreamWidgetQuery, Widget>
    {
    }
}
