// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.DotNet.ScenarioTests.Common;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.DotNet.ScenarioTests.SdkTemplateTests;

/// <summary>
/// Tests that validate template instantiation works correctly across different locales.
/// These tests verify that the .NET CLI and templates function properly when 
/// DOTNET_CLI_UI_LANGUAGE is set to various supported cultures.
/// </summary>
/// <remarks>
/// The tests are split across multiple classes because xUnit runs the tests of a class serially.
/// Separate classes are separate test collections that can run in parallel.
/// </remarks>
public abstract class LocalizedTemplateTestsBase : IClassFixture<ScenarioTestFixture>
{
    private protected readonly ScenarioTestFixture _scenarioTestInput;
    private protected readonly DotNetSdkHelper _sdkHelper;

    /// <summary>
    /// Supported .NET CLI locales based on SDK's localization support.
    /// </summary>
    protected static readonly string[] SupportedCultures = new[]
    {
        "en-US",  // English (United States)
        "de-DE",  // German (Germany)
        "es-ES",  // Spanish (Spain)
        "fr-FR",  // French (France)
        "it-IT",  // Italian (Italy)
        "ja-JP",  // Japanese (Japan)
        "ko-KR",  // Korean (Korea)
        "pt-BR",  // Portuguese (Brazil)
        "ru-RU",  // Russian (Russia)
        "tr-TR",  // Turkish (Turkey)
        "zh-CN",  // Chinese (Simplified, China)
        "zh-TW",  // Chinese (Traditional, Taiwan)
    };

    /// <summary>
    /// All supported programming languages in .NET.
    /// </summary>
    protected static readonly DotNetLanguage[] AllLanguages = Enum.GetValues<DotNetLanguage>();

    protected LocalizedTemplateTestsBase(ScenarioTestFixture testInput, ITestOutputHelper outputHelper)
    {
        if (string.IsNullOrEmpty(testInput.DotNetRoot))
        {
            throw new ArgumentException("sdk root must be set for sdk tests");
        }

        _scenarioTestInput = testInput;
        _sdkHelper = new DotNetSdkHelper(outputHelper, _scenarioTestInput.DotNetRoot, _scenarioTestInput.SdkVersion, _scenarioTestInput.BinlogDir);
    }

    protected void VerifyTemplateInstantiation(string culture, DotNetSdkTemplate template, DotNetLanguage language)
    {
        // Don't use the cli language name in the project name because it may contain '#': https://github.com/dotnet/roslyn/issues/51692
        string projectName = $"LocalizedTemplateTests_{template}_{language}_{SanitizeCultureName(culture)}";
        string projectDirectory = Path.Combine(_scenarioTestInput.TestRoot, projectName);
        
        Directory.CreateDirectory(projectDirectory);

        // Instantiate the template with the specified culture
        _sdkHelper.ExecuteNew(
            template.GetName(), 
            projectName, 
            projectDirectory, 
            language.ToCliName(),
            customArgs: null,
            culture: culture);

        // Verify the template was created successfully by building it
        _sdkHelper.ExecuteBuild(projectDirectory, culture: culture);
    }

    protected static IEnumerable<object[]> GetLocaleAndTemplateData(IEnumerable<DotNetSdkTemplate> templates)
    {
        var languages = new[] { DotNetLanguage.CSharp }; // Start with C# for broad locale coverage

        foreach (var culture in SupportedCultures)
        {
            foreach (var template in templates)
            {
                foreach (var language in languages)
                {
                    yield return new object[] { culture, template, language };
                }
            }
        }
    }

    /// <summary>
    /// Sanitizes culture name for use in directory/project names by replacing hyphens with underscores.
    /// </summary>
    protected static string SanitizeCultureName(string culture)
    {
        return culture.Replace("-", "_");
    }
}

public class LocalizedTemplateTests : LocalizedTemplateTestsBase
{
    public LocalizedTemplateTests(ScenarioTestFixture testInput, ITestOutputHelper outputHelper)
        : base(testInput, outputHelper)
    {
    }

    [Theory]
    [MemberData(nameof(GetCoreTemplateLocaleData))]
    [Trait("Category", "Offline")]
    public void VerifyTemplateInstantiationInLocale(string culture, DotNetSdkTemplate template, DotNetLanguage language)
        => VerifyTemplateInstantiation(culture, template, language);

    /// <summary>
    /// Gets test data combining locales with core templates.
    /// </summary>
    /// <remarks>
    /// The console template isn't included because <see cref="LocalizedConsoleTemplateTests.VerifyConsoleTemplateWithBuildAndRun"/>
    /// instantiates and builds it in every locale for every language.
    /// </remarks>
    public static IEnumerable<object[]> GetCoreTemplateLocaleData()
    {
        DotNetSdkTemplate[] coreTemplates =
        {
            DotNetSdkTemplate.ClassLib,
        };

        return GetLocaleAndTemplateData(coreTemplates);
    }
}

public class LocalizedAspNetCoreTemplateTests : LocalizedTemplateTestsBase
{
    public LocalizedAspNetCoreTemplateTests(ScenarioTestFixture testInput, ITestOutputHelper outputHelper)
        : base(testInput, outputHelper)
    {
    }

    [Theory]
    [MemberData(nameof(GetAspNetCoreTemplateLocaleData))]
    [Trait("Category", "Offline")]
    public void VerifyAspNetCoreTemplateInstantiationInLocale(string culture, DotNetSdkTemplate template, DotNetLanguage language)
        => VerifyTemplateInstantiation(culture, template, language);

    /// <summary>
    /// Gets test data combining locales with ASP.NET Core templates.
    /// </summary>
    public static IEnumerable<object[]> GetAspNetCoreTemplateLocaleData()
    {
        var aspNetCoreTemplates = new List<DotNetSdkTemplate>
        {
            DotNetSdkTemplate.Web,
            DotNetSdkTemplate.Mvc,
            DotNetSdkTemplate.Razor
        };

        // WebApi requires portable assets
        if (!ScenarioTestFixture.IsCategoryExcluded("RequiresPortableAssets"))
        {
            aspNetCoreTemplates.Add(DotNetSdkTemplate.WebApi);
        }

        return GetLocaleAndTemplateData(aspNetCoreTemplates);
    }
}

public class LocalizedConsoleTemplateTests : LocalizedTemplateTestsBase
{
    public LocalizedConsoleTemplateTests(ScenarioTestFixture testInput, ITestOutputHelper outputHelper)
        : base(testInput, outputHelper)
    {
    }

    [Theory]
    [MemberData(nameof(GetCoreTemplatesWithLocales))]
    [Trait("Category", "Offline")]
    public void VerifyConsoleTemplateWithBuildAndRun(string culture, DotNetLanguage language)
    {
        string projectName = $"LocalizedTemplateTests_ConsoleRun_{language}_{SanitizeCultureName(culture)}";
        string projectDirectory = Path.Combine(_scenarioTestInput.TestRoot, projectName);
        
        Directory.CreateDirectory(projectDirectory);

        // Instantiate console template with the specified culture
        _sdkHelper.ExecuteNew(
            DotNetSdkTemplate.Console.GetName(), 
            projectName, 
            projectDirectory, 
            language.ToCliName(),
            customArgs: null,
            culture: culture);

        // Build the project
        _sdkHelper.ExecuteBuild(projectDirectory, culture: culture);

        // Run the project to verify it executes successfully. It was just built, so skip the redundant incremental build.
        _sdkHelper.ExecuteRun(projectDirectory, frameworks: null, culture: culture, noBuild: true);
    }

    /// <summary>
    /// Gets test data for console templates with all languages across supported locales.
    /// This provides more focused testing of the most common template with deeper language coverage.
    /// </summary>
    public static IEnumerable<object[]> GetCoreTemplatesWithLocales()
    {
        foreach (var culture in SupportedCultures)
        {
            foreach (var language in AllLanguages)
            {
                yield return new object[] { culture, language };
            }
        }
    }
}
