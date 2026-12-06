using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using JasperFx;
using JasperFx.Core.IoC;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolverine.ErrorHandling;
using Wolverine.FluentValidation.Internals;

namespace Wolverine.FluentValidation;

public enum RegistrationBehavior
{
    /// <summary>
    ///     Let Wolverine discover and register the Fluent Validation validators
    /// </summary>
    DiscoverAndRegisterValidators,

    /// <summary>
    ///     Assume that the validators are registered outside of Wolverine
    /// </summary>
    ExplicitRegistration
}

public static class WolverineFluentValidationExtensions
{
    /// <summary>
    ///     Apply FluentValidation middleware to message handlers that have known validators
    ///     in the underlying container, with full access to FluentValidation configuration.
    /// </summary>
    /// <param name="options"></param>
    /// <param name="configure">Action to configure FluentValidation behavior and validator options</param>
    /// <returns></returns>
    public static WolverineOptions UseFluentValidation(this WolverineOptions options,
        Action<FluentValidationConfiguration> configure)
    {
        var config = new FluentValidationConfiguration();
        configure(config);
        return options.UseFluentValidation(config.RegistrationBehavior, config.IncludeInternalTypes);
    }

    /// <summary>
    ///     Apply FluentValidation middleware to message handlers that have known validators
    ///     in the underlying container
    /// </summary>
    /// <param name="options"></param>
    /// <param name="behavior"></param>
    /// <param name="includeInternalTypes">When true, also discovers validators with internal visibility</param>
    /// <returns></returns>
    // The DiscoverAndRegisterValidators path runs FluentValidation's
    // AssemblyScanner over options.ApplicationAssembly. AssemblyScanResult
    // .ValidatorType is `Type` without DAM annotations, so the trimmer cannot
    // verify that ServiceDescriptor's ctor requirement (PublicConstructors)
    // is satisfied. The scan path is inherently not AOT-friendly — AOT
    // consumers should use RegistrationBehavior.ExplicitRegistration and
    // wire validators by hand, which is fully trim-clean. See AOT guide.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "FluentValidation AssemblyScanner discovery path is non-AOT by design; AOT consumers use RegistrationBehavior.ExplicitRegistration. See AOT guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "ConnectImplementationsToTypesClosing closure receives an unannotated Type; HasConstructorsWithArguments inspects the validator's public constructors. The validator types are statically referenced by user code (the IValidator<T> implementations) and preserved by the assembly scan's discovery. Non-AOT path; AOT consumers use RegistrationBehavior.ExplicitRegistration.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "AssemblyScanResult.ValidatorType is not DAM-annotated by FluentValidation; the scan path is non-AOT by design. AOT consumers use RegistrationBehavior.ExplicitRegistration. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "JasperFx ServiceCollectionExtensions.Scan closes open-generic IValidator<T> registrations via MakeGenericType at startup. The validator assemblies are statically known to the application; AOT consumers use RegistrationBehavior.ExplicitRegistration.")]
    public static WolverineOptions UseFluentValidation(this WolverineOptions options,
        RegistrationBehavior behavior = RegistrationBehavior.DiscoverAndRegisterValidators,
        bool includeInternalTypes = false)
    {
        if (options.Services.Any(x => x.ServiceType == typeof(WolverineFluentValidationMarker)))
        {
            return options;
        }

        options.Services.TryAddSingleton(typeof(IFailureAction<>), typeof(FailureAction<>));

        options.ConfigureLazily(o =>
        {
            if (behavior == RegistrationBehavior.DiscoverAndRegisterValidators)
            {
                // GH-6193: scan the application assembly the host is going to settle on, without assigning it.
                // Writing JasperFx's guess into ApplicationAssembly made it look like an explicit choice, so under
                // WebApplicationFactory / Alba the test project was scanned for handlers instead of the application
                // IHostEnvironment.ApplicationName names (the GH-5667 fix never ran)
                var assemblies = options.Assemblies.ToList();
                if (options.ApplicationAssembly == null)
                {
                    using var provider = options.Services.BuildServiceProvider();
                    var jasperFxOptions = provider.GetService<IOptions<JasperFxOptions>>();
                    if (jasperFxOptions?.Value == null)
                    {
                        throw new InvalidOperationException(
                            "Wolverine (and JasperFx) have not been able to determine the ApplicationAssembly. Please set that explicitly");
                    }

                    var application = options.ProvisionalApplicationAssembly(provider.GetService<IHostEnvironment>(),
                        jasperFxOptions.Value);
                    if (application != null && !assemblies.Contains(application))
                    {
                        assemblies.Insert(0, application);
                    }
                }

                // Use FluentValidation's own AssemblyScanner when internal types are needed,
                // since Lamar's ConnectImplementationsToTypesClosing only finds public types.
                if (includeInternalTypes)
                {
                    var scanResults =
                        global::FluentValidation.AssemblyScanner.FindValidatorsInAssemblies(assemblies,
                            includeInternalTypes: true);

                    foreach (var result in scanResults)
                    {
                        var lifetime = result.ValidatorType.HasConstructorsWithArguments()
                            ? ServiceLifetime.Scoped
                            : ServiceLifetime.Singleton;

                        options.Services.TryAdd(new ServiceDescriptor(result.InterfaceType, result.ValidatorType,
                            lifetime));
                    }
                }
                else
                {
                    options.Services.Scan(x =>
                    {
                        foreach (var assembly in assemblies) x.Assembly(assembly);

                        x.ConnectImplementationsToTypesClosing(typeof(IValidator<>),
                            type => type.HasConstructorsWithArguments()
                                ? ServiceLifetime.Scoped
                                : ServiceLifetime.Singleton);
                    });
                }
            }
        });

        options.OnException<ValidationException>().Discard();
        options.Policies.Add<FluentValidationPolicy>();

        options.Services.AddSingleton<WolverineFluentValidationMarker>();

        return options;
    }
}