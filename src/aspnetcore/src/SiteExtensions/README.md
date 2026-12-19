# SiteExtensions

Site extensions are extensions specific to Azure App Services.

## Description

The following contains a description of each sub-directory in the `SiteExtensions` directory.

- `LoggingAggregate`: Site extensions for logging integration for ASP.NET Core applications on Azure App Service.
- `Runtime`: This site extension installs Microsoft.AspNetCore.App and Microsoft.NetCore.App shared runtimes.

## Development Setup

### Build

To build this specific project from source, follow the instructions [on building the project](../../docs/BuildFromSource.md#step-3-build-the-repo).

After building the native and managed projects, including the shared framework layout and packages, run
the following commands inside this directory:
```powershell
> ./build.cmd -arch x64 -pack -noBuildDeps -noBuildNative
> ./build.cmd -arch x86 -pack -noBuildDeps -noBuildNative
```

Both the VMR and in-repo builds use `SiteExtensions.proj` to package the local runtime layout,
the current release's logging content, and the logging extension for older supported releases.
The logging package is published as `Microsoft.AspNetCore.AzureAppServices.SiteExtension.<major>.<minor>.x64`
and `Microsoft.AspNetCore.AzureAppServices.SiteExtension.<major>.<minor>.x86`; each contains all supported
runtime versions for only its own architecture. These versioned packages can be consumed by later releases.

## More Information

For more information, see the [ASP.NET Core README](../../README.md).
