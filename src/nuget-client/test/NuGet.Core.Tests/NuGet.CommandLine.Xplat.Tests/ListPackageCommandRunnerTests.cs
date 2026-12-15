// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.ListPackage;
using NuGet.CommandLine.XPlat.Utility;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol.Core.Types;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests
{
    public class ListPackageCommandRunnerTests
    {
        public class TopLevelPackagesFilterForOutdated
        {
            [Fact]
            public void FiltersAutoReferencedPackages()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.TopLevelPackagesFilterForOutdated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference(autoReference: true);

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.False(result);
            }

            [Fact]
            public void DoesNotFilterPackagesWithLatestMetadataNull()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.TopLevelPackagesFilterForOutdated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference();
                installedPackageReference.LatestPackageMetadata = null;

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }

            [Fact]
            public void DoesNotFilterPackagesWithNewerVersionAvailable()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.TopLevelPackagesFilterForOutdated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference(
                    latestPackageVersionString: "2.0.0");

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }
        }

        public class TransitivePackagesFilterForOutdated
        {
            [Fact]
            public void DoesNotFilterPackagesWithLatestMetadataNull()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.TransitivePackagesFilterForOutdated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference();
                installedPackageReference.LatestPackageMetadata = null;

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }

            [Fact]
            public void DoesNotFilterPackagesWithNewerVersionAvailable()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.TransitivePackagesFilterForOutdated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference(
                    latestPackageVersionString: "2.0.0");

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }

            [Theory]
            [InlineData(false, false)]
            [InlineData(false, true)]
            [InlineData(true, false)]
            [InlineData(true, true)]
            public void FiltersFrameworkPackagesCollectionWithOutdatedMetadata(
                bool includeTopLevelPositives,
                bool includeTransitivePositives)
            {
                // Arrange
                var packages = new FrameworkPackages("net40", "net40");
                var topLevelPackages =
                    new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(resolvedPackageVersionString: "2.0.0",
                            latestPackageVersionString: "2.0.0")
                    };
                var transitivePackages =
                    new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(resolvedPackageVersionString: "2.0.0",
                            latestPackageVersionString: "2.0.0")
                    };

                if (includeTopLevelPositives)
                {
                    topLevelPackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(
                        resolvedPackageVersionString: "2.0.0", latestPackageVersionString: "3.0.0"));
                }

                if (includeTransitivePositives)
                {
                    transitivePackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(
                        resolvedPackageVersionString: "2.0.0", latestPackageVersionString: "3.0.0"));
                }

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                packages.TopLevelPackages = topLevelPackages;
                packages.TransitivePackages = transitivePackages;
                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(path: "", packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Outdated,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true, prerelease: false, highestPatch: false, highestMinor: false,
                    auditSources: null,
                    logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);

                // Act
                var isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs);

                var a = new ListPackageCommandRunner(new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null));
                var b = a.UpdatePackagesWithSourceMetadata(allPackages, null, listPackageArgs);

                // Assert
                Assert.Equal(includeTopLevelPositives || includeTransitivePositives, isFilteredSetNonEmpty);
                Assert.Equal(includeTopLevelPositives ? 1 : 0, allPackages.First().TopLevelPackages.Count());
                Assert.Equal(includeTransitivePositives ? 1 : 0, allPackages.First().TransitivePackages.Count());
            }

            [Fact]
            public async Task UpdatePackages_WithNullSourceMetadata_Succeeds()
            {
                // Arrange
                ListPackageCommandRunner listPackageRunner = new ListPackageCommandRunner(new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null));
                FrameworkPackages packages = new FrameworkPackages("net40", "net40");
                List<InstalledPackageReference> topLevelPackages =
                    new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(resolvedPackageVersionString: "2.0.0",
                            latestPackageVersionString: "3.0.0")
                    };
                List<InstalledPackageReference> transitivePackages =
                    new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(resolvedPackageVersionString: "2.0.0",
                            latestPackageVersionString: "3.0.0")
                    };

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                packages.TopLevelPackages = topLevelPackages;
                packages.TransitivePackages = transitivePackages;
                List<FrameworkPackages> allPackages = new List<FrameworkPackages> { packages };
                ListPackageArgs listPackageArgs = new ListPackageArgs(path: "", packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Outdated,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true, prerelease: false, highestPatch: true, highestMinor: true,
                    auditSources: null,
                    logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);

                // Act
                var emptyPackageSearchMetadata = new Dictionary<string, List<IPackageSearchMetadata>>(capacity: allPackages.Count);
                Exception exception = await Record.ExceptionAsync(async () => await listPackageRunner.UpdatePackagesWithSourceMetadata(allPackages, emptyPackageSearchMetadata, listPackageArgs));

                // Assert
                Assert.Null(exception);
            }

            [Theory]
            [InlineData(false, "1.0.0-preview", true, false, false, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(true, "1.0.0-preview", true, false, false, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(false, "1.0.0-preview", true, true, false, false, "1.0.0-preview", nameof(UpdateLevel.NoUpdate))]
            [InlineData(true, "1.0.0-preview", true, true, false, false, "1.0.0-preview", nameof(UpdateLevel.NoUpdate))]
            [InlineData(false, "2.0.0", false, false, false, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(true, "2.0.0", false, false, false, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(false, "1.1.0", true, false, true, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(true, "1.1.0", true, false, true, false, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(false, "2.0.0", true, false, false, true, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(true, "2.0.0", true, false, false, true, null, nameof(UpdateLevel.NoUpdate))]
            [InlineData(false, "2.0.0", true, false, false, false, "2.0.0", nameof(UpdateLevel.Major))]
            [InlineData(true, "2.0.0", true, false, false, false, "2.0.0", nameof(UpdateLevel.Major))]
            [InlineData(true, "1.1.0", true, false, false, true, "1.1.0", nameof(UpdateLevel.Minor))]
            [InlineData(true, "1.0.1", true, false, true, false, "1.0.1", nameof(UpdateLevel.Patch))]
            public async Task UpdatePackages_WithSourceMetadata_RespectsVersionConstraints(
                bool isTransitive,
                string sourceVersion,
                bool isListed,
                bool includePrerelease,
                bool highestPatch,
                bool highestMinor,
                string expectedVersion,
                string expectedUpdateLevel)
            {
                var runner = new ListPackageCommandRunner(new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null));
                var installedPackage = ListPackageTestHelper.CreateInstalledPackageReference(
                    resolvedPackageVersionString: "1.0.0-preview",
                    latestPackageVersionString: sourceVersion);
                installedPackage.UpdateLevel = UpdateLevel.Major;

                var sourceMetadata = new Mock<IPackageSearchMetadata>();
                sourceMetadata.Setup(m => m.Identity).Returns(installedPackage.LatestPackageMetadata.Identity);
                sourceMetadata.Setup(m => m.IsListed).Returns(isListed);
                var metadata = new Dictionary<string, List<IPackageSearchMetadata>>
                {
                    [installedPackage.Name] = new List<IPackageSearchMetadata> { sourceMetadata.Object }
                };
                var framework = new FrameworkPackages("net10.0", "net10.0")
                {
                    TopLevelPackages = isTransitive ? new List<InstalledPackageReference>() : new List<InstalledPackageReference> { installedPackage },
                    TransitivePackages = isTransitive ? new List<InstalledPackageReference> { installedPackage } : new List<InstalledPackageReference>()
                };
                var args = new ListPackageArgs(
                    path: "",
                    packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Outdated,
                    renderer: new ListPackageConsoleRenderer(TextWriter.Null, TextWriter.Null),
                    includeTransitive: true,
                    prerelease: includePrerelease,
                    highestPatch: highestPatch,
                    highestMinor: highestMinor,
                    auditSources: null,
                    logger: NullLogger.Instance,
                    cancellationToken: CancellationToken.None);

                await runner.UpdatePackagesWithSourceMetadata(new List<FrameworkPackages> { framework }, metadata, args);

                if (expectedVersion is null)
                {
                    Assert.Null(installedPackage.LatestPackageMetadata);
                }
                else
                {
                    Assert.Same(sourceMetadata.Object, installedPackage.LatestPackageMetadata);
                    Assert.Equal(expectedVersion, installedPackage.LatestPackageMetadata.Identity.Version.ToNormalizedString());
                }
                Assert.Equal(expectedUpdateLevel, installedPackage.UpdateLevel.ToString());
            }
        }

        public class PackagesFilterForDeprecated
        {
            [Fact]
            public void FiltersPackagesWithoutDeprecationMetadata()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.PackagesFilterForDeprecated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference();

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.False(result);
            }

            [Fact]
            public void DoesNotFilterPackagesWithDeprecationMetadata()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.PackagesFilterForDeprecated;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference(isDeprecated: true);

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }

            [Theory]
            [InlineData(false, false)]
            [InlineData(false, true)]
            [InlineData(true, false)]
            [InlineData(true, true)]
            public void FiltersFrameworkPackagesCollectionWithDeprecationMetadata(
                bool includeTopLevelPositives,
                bool includeTransitivePositives)
            {
                // Arrange
                var packages = new FrameworkPackages("net40", "net40");
                var topLevelPackages =
                    new List<InstalledPackageReference> { ListPackageTestHelper.CreateInstalledPackageReference() };
                var transitivePackages =
                    new List<InstalledPackageReference> { ListPackageTestHelper.CreateInstalledPackageReference() };
                if (includeTopLevelPositives)
                {
                    topLevelPackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(isDeprecated: true));
                }
                if (includeTransitivePositives)
                {
                    transitivePackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(isDeprecated: true));
                }

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                packages.TopLevelPackages = topLevelPackages;
                packages.TransitivePackages = transitivePackages;
                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(path: "", packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Deprecated,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true, prerelease: false, highestPatch: false, highestMinor: false, auditSources: null, logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);

                // Act
                var isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs);

                // Assert
                Assert.Equal(includeTopLevelPositives || includeTransitivePositives, isFilteredSetNonEmpty);
                Assert.Equal(includeTopLevelPositives ? 1 : 0, allPackages.First().TopLevelPackages.Count());
                Assert.Equal(includeTransitivePositives ? 1 : 0, allPackages.First().TransitivePackages.Count());
            }
        }

        public class PackagesFilterForVulnerable
        {
            [Fact]
            public void FiltersPackagesWithoutVulnerableMetadata()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.PackagesFilterForVulnerable;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference();

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.False(result);
            }

            [Fact]
            public void DoesNotFilterPackagesWithVulnerableMetadata()
            {
                // Arrange
                Func<InstalledPackageReference, bool> filter = ListPackageHelper.PackagesFilterForVulnerable;
                var installedPackageReference = ListPackageTestHelper.CreateInstalledPackageReference(vulnerabilityCount: 1);

                // Act
                bool result = filter.Invoke(installedPackageReference);

                // Assert
                Assert.True(result);
            }

            [Theory]
            [InlineData(false, false)]
            [InlineData(false, true)]
            [InlineData(true, false)]
            [InlineData(true, true)]
            public void FiltersFrameworkPackagesCollectionWithVulnerableMetadata(
                bool includeTopLevelPositives,
                bool includeTransitivePositives)
            {
                // Arrange
                var packages = new FrameworkPackages("net40", "net40");
                var topLevelPackages =
                    new List<InstalledPackageReference> { ListPackageTestHelper.CreateInstalledPackageReference() };
                var transitivePackages =
                    new List<InstalledPackageReference> { ListPackageTestHelper.CreateInstalledPackageReference() };
                if (includeTopLevelPositives)
                {
                    topLevelPackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(vulnerabilityCount: 1));
                }
                if (includeTransitivePositives)
                {
                    transitivePackages.Add(ListPackageTestHelper.CreateInstalledPackageReference(vulnerabilityCount: 1));
                }

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                packages.TopLevelPackages = topLevelPackages;
                packages.TransitivePackages = transitivePackages;
                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(path: "", packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Vulnerable,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true, prerelease: false, highestPatch: false, highestMinor: false, auditSources: null, logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);

                // Act
                var isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs);

                // Assert
                Assert.Equal(includeTopLevelPositives || includeTransitivePositives, isFilteredSetNonEmpty);
                Assert.Equal(includeTopLevelPositives ? 1 : 0, allPackages.First().TopLevelPackages.Count());
                Assert.Equal(includeTransitivePositives ? 1 : 0, allPackages.First().TransitivePackages.Count());
            }

            [Fact]
            public void FilterPackages_WithSuppressedAdvisories_FiltersFullySuppressedAndKeepsPartiallySuppressed()
            {
                // Arrange
                var packages = new FrameworkPackages("net8.0", "net8.0")
                {
                    TopLevelPackages = new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "FullySuppressedTop", vulnerabilityCount: 1),
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "PartiallySuppressedTop", vulnerabilityCount: 2),
                    },
                    TransitivePackages = new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "FullySuppressedTransitive", vulnerabilityCount: 1),
                    }
                };

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(
                    path: "",
                    packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Vulnerable,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true,
                    prerelease: false,
                    highestPatch: false,
                    highestMinor: false,
                    auditSources: null,
                    logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);
                var suppressedAdvisories = new HashSet<string>(StringComparer.Ordinal) { "http://example/advisory0" };

                // Act
                bool isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs, suppressedAdvisories);
                bool hasAutoReference = false;
                List<ListPackageReportFrameworkPackage> reportFrameworks = ProjectPackagesPrintUtility.GetPackagesMetadata(
                    allPackages,
                    listPackageArgs,
                    ref hasAutoReference,
                    suppressedAdvisories);

                // Assert
                Assert.True(isFilteredSetNonEmpty);
                InstalledPackageReference remainingTopLevel = Assert.Single(allPackages.Single().TopLevelPackages);
                Assert.Equal("PartiallySuppressedTop", remainingTopLevel.Name);
                Assert.Empty(allPackages.Single().TransitivePackages);

                ListPackageReportFrameworkPackage reportFramework = Assert.Single(reportFrameworks);
                ListReportPackage reportedPackage = Assert.Single(reportFramework.TopLevelPackages);
                Assert.Equal("PartiallySuppressedTop", reportedPackage.PackageId);
                var reportedVulnerability = Assert.Single(reportedPackage.Vulnerabilities);
                Assert.Equal("http://example/advisory1", reportedVulnerability.AdvisoryUrl.OriginalString);
                Assert.Null(reportFramework.TransitivePackages);
            }

            [Fact]
            public void FilterPackages_WhenAllAdvisoriesSuppressed_ReturnsFalse()
            {
                // Arrange
                var packages = new FrameworkPackages("net8.0", "net8.0")
                {
                    TopLevelPackages = new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "PackageA", vulnerabilityCount: 1),
                    },
                    TransitivePackages = new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "PackageB", vulnerabilityCount: 2),
                    }
                };

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(
                    path: "",
                    packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Vulnerable,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: true,
                    prerelease: false,
                    highestPatch: false,
                    highestMinor: false,
                    auditSources: null,
                    logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);
                var suppressedAdvisories = new HashSet<string>(StringComparer.Ordinal)
                {
                    "http://example/advisory0",
                    "http://example/advisory1"
                };

                // Act
                bool isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs, suppressedAdvisories);

                // Assert
                Assert.False(isFilteredSetNonEmpty);
                Assert.Empty(allPackages.Single().TopLevelPackages);
                Assert.Empty(allPackages.Single().TransitivePackages);
            }

            [Fact]
            public void FilterPackages_WithSuppressedAdvisoryDifferentCase_DoesNotSuppress()
            {
                // Arrange
                var packages = new FrameworkPackages("net8.0", "net8.0")
                {
                    TopLevelPackages = new List<InstalledPackageReference>
                    {
                        ListPackageTestHelper.CreateInstalledPackageReference(packageId: "PackageA", vulnerabilityCount: 1),
                    },
                    TransitivePackages = new List<InstalledPackageReference>()
                };

                var output = new StringBuilder();
                var error = new StringBuilder();
                using TextWriter consoleOut = new StringWriter(output);
                using TextWriter consoleError = new StringWriter(error);

                var allPackages = new List<FrameworkPackages> { packages };
                var listPackageArgs = new ListPackageArgs(
                    path: "",
                    packageSources: new List<PackageSource>(),
                    frameworks: new List<string>(),
                    reportType: ReportType.Vulnerable,
                    renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                    includeTransitive: false,
                    prerelease: false,
                    highestPatch: false,
                    highestMinor: false,
                    auditSources: null,
                    logger: new Mock<ILogger>().Object,
                    cancellationToken: CancellationToken.None);
                var suppressedAdvisories = new HashSet<string>(StringComparer.Ordinal) { "HTTP://EXAMPLE/ADVISORY0" };

                // Act
                bool isFilteredSetNonEmpty = ListPackageCommandRunner.FilterPackages(allPackages, listPackageArgs, suppressedAdvisories);

                // Assert
                Assert.True(isFilteredSetNonEmpty);
                Assert.Single(allPackages.Single().TopLevelPackages);
            }
        }

        [Fact]
        public async Task GetPackageMetadataAsync_WithEmptyPackageSources_DoesNotThrowDivideByZero()
        {
            // Arrange
            var packages = new FrameworkPackages("net40", "net40");
            var topLevelPackages = new List<InstalledPackageReference>
            {
                ListPackageTestHelper.CreateInstalledPackageReference("TestPackage")
            };
            packages.TopLevelPackages = topLevelPackages;
            var allPackages = new List<FrameworkPackages> { packages };

            var output = new StringBuilder();
            var error = new StringBuilder();
            using TextWriter consoleOut = new StringWriter(output);
            using TextWriter consoleError = new StringWriter(error);

            // Create ListPackageArgs with empty packageSources list to trigger the divide by zero scenario
            var listPackageArgs = new ListPackageArgs(
                path: "",
                packageSources: new List<PackageSource>(), // Empty package sources - this would cause divide by zero
                frameworks: new List<string>(),
                reportType: ReportType.Outdated, // This will trigger the code path that calls GetPackageMetadataAsync
                renderer: new ListPackageConsoleRenderer(consoleOut, consoleError),
                includeTransitive: false,
                prerelease: false,
                highestPatch: false,
                highestMinor: false,
                auditSources: null,
                logger: new Mock<ILogger>().Object,
                cancellationToken: CancellationToken.None);

            var listPackageRunner = new ListPackageCommandRunner(new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null));

            // Act & Assert - Call the method directly since it's now internal
            Exception exception = await Record.ExceptionAsync(async () =>
            {
                await listPackageRunner.GetPackageMetadataAsync(allPackages, listPackageArgs);
            });

            Assert.Null(exception);
        }
    }
}
