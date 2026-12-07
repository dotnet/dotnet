#!/usr/bin/env bash

### This script provides shared functionality for initializing the source build toolset.
### It handles custom SDK setup, MSBuild SDK resolver initialization, and toolset preparation.

set -euo pipefail

# Rewrites the SDK version entries of a global.json in place. Both the "sdk"/"version" and the
# "tools"/"dotnet" entries hold the version of the SDK used to build and are read during the build:
# the MSBuild SDK resolver uses the former, Arcade's tools.sh the latter. Each substitution is scoped
# to the object that owns the key so that unrelated entries elsewhere in the file are left alone.
# Written with sed rather than jq because jq isn't guaranteed to be present on the build images, and
# via a temporary file because the -i flag isn't portable across GNU and BSD sed.
function update_global_json_sdk_version() {
  local global_json_file="$1"
  local sdk_version="$2"
  local tmp_file="${global_json_file}.tmp"

  sed -E \
    -e "/\"sdk\"[[:space:]]*:/,/\}/ s|(\"version\"[[:space:]]*:[[:space:]]*\")[^\"]*\"|\1${sdk_version}\"|" \
    -e "/\"tools\"[[:space:]]*:/,/\}/ s|(\"dotnet\"[[:space:]]*:[[:space:]]*\")[^\"]*\"|\1${sdk_version}\"|" \
    "$global_json_file" > "$tmp_file"
  mv "$tmp_file" "$global_json_file"
}

function source_only_toolset_init() {
  local custom_sdk_dir="$1"
  local custom_packages_dir="$2"
  local binary_log="$3"
  local is_running_tests="${4:-false}"
  local properties=("${@:5}")  # All remaining arguments are properties

  echo "Initializing source-only toolset..."

  # Determine the script directory and navigate up to the repository root
  local script_dir="$( cd "$( dirname "${BASH_SOURCE[0]}" )" && pwd )"
  local repo_root="$( cd "${script_dir}/.." && pwd )"

  # Set up custom SDK if specified
  if [ -n "$custom_sdk_dir" ]; then
    if [ ! -d "$custom_sdk_dir" ]; then
      echo "ERROR: Custom SDK directory '$custom_sdk_dir' does not exist"
      exit 1
    fi
    if [ ! -x "$custom_sdk_dir/dotnet" ]; then
      echo "ERROR: Custom SDK '$custom_sdk_dir/dotnet' does not exist or is not executable"
      exit 1
    fi
    # Query --list-sdks rather than --version because --version resolves global.json from the current
    # working directory and fails if the custom SDK is older than the version currently in global.json.
    SDK_VERSION=$("$custom_sdk_dir/dotnet" --list-sdks | awk 'END {print $1}')
    if [ -z "$SDK_VERSION" ]; then
      echo "ERROR: Custom SDK directory '$custom_sdk_dir' does not contain any SDKs"
      exit 1
    fi
    export SDK_VERSION
    export CLI_ROOT="$custom_sdk_dir"
    echo "Using custom bootstrap SDK from '$CLI_ROOT', version '$SDK_VERSION'"

    # Point the root global.json at the custom SDK. The SDK resolver and Arcade's tooling both resolve the
    # SDK through this file, so a version that doesn't match the SDK being used fails the build with
    # "A compatible .NET SDK was not found" before anything gets built. The repositories underneath get the
    # same treatment from the UpdateGlobalJsonVersions target in repo-projects/Directory.Build.targets.
    update_global_json_sdk_version "$repo_root/global.json" "$SDK_VERSION"
  else
    sdkLine=$(grep -m 1 'dotnet' "$repo_root/global.json")
    sdkPattern="\"dotnet\" *: *\"(.*)\""
    if [[ $sdkLine =~ $sdkPattern ]]; then
      export SDK_VERSION=${BASH_REMATCH[1]}
      export CLI_ROOT="$repo_root/.dotnet"
    fi
  fi

  # Set _InitializeDotNetCli & DOTNET_INSTALL_DIR so that eng/common/tools.sh doesn't attempt to restore the SDK.
  export _InitializeDotNetCli="$CLI_ROOT"
  export DOTNET_INSTALL_DIR="$CLI_ROOT"

  # Don't use the global nuget cache folder when building source-only which
  # restores prebuilt packages that should never get into the global nuget cache.
  export NUGET_PACKAGES="$repo_root/.packages/"

  if [[ "$is_running_tests" == true ]]; then
    # Use a custom package cache for tests to make prebuilt detection work.
    export NUGET_PACKAGES="${NUGET_PACKAGES}tests/"
  fi

  echo "NuGet packages cache: '${NUGET_PACKAGES}'"

  # Find the Arcade SDK version and set env vars for the msbuild sdk resolver
  local packageVersionsPath=''
  local packagesDir="$repo_root/prereqs/packages/"
  local packagesArchiveDir="${packagesDir}archive/"
  local packagesPreviouslySourceBuiltDir="${packagesDir}previously-source-built/"
  local tempDir=""

  if [[ "$custom_packages_dir" != "" && -f "$custom_packages_dir/PackageVersions.props" ]]; then
    packageVersionsPath="$custom_packages_dir/PackageVersions.props"
  elif [ -d "$packagesArchiveDir" ]; then
    sourceBuiltArchive=$(find "$packagesArchiveDir" -maxdepth 1 -name 'Private.SourceBuilt.Artifacts*.tar.gz')
    if [ -f "${packagesPreviouslySourceBuiltDir}PackageVersions.props" ]; then
      packageVersionsPath=${packagesPreviouslySourceBuiltDir}PackageVersions.props
    elif [ -f "$sourceBuiltArchive" ]; then
      # Extract safely into a private temporary directory and ensure cleanup.
      tempDir="$(mktemp -d)"
      trap "rm -rf '${tempDir}'" EXIT # tempDir is local, use double quotes to expand.
      tar -xzf "$sourceBuiltArchive" -C "$tempDir" PackageVersions.props
      packageVersionsPath="$tempDir/PackageVersions.props"
    fi
  fi

  if [ ! -f "$packageVersionsPath" ]; then
    echo "Cannot find PackageVersions.props.  Debugging info:"
    echo "  Attempted custom PVP path: $custom_packages_dir/PackageVersions.props"
    echo "  Attempted previously-source-built path: ${packagesPreviouslySourceBuiltDir}PackageVersions.props"
    echo "  Attempted archive path: $packagesArchiveDir"
    exit 1
  fi

  # Extract toolset packages

  # Ensure that by default, the bootstrap version of the toolset SDK is used. Source-build infra
  # projects use bootstrap toolset SDKs, and would fail to find it in the build. The repo
  # projects overwrite this so that they use the source-built toolset SDK instad.

  # 1. Microsoft.DotNet.Arcade.Sdk
  arcadeSdkLine=$(grep -m 1 'MicrosoftDotNetArcadeSdkVersion' "$packageVersionsPath")
  arcadeSdkPattern="<MicrosoftDotNetArcadeSdkVersion>(.*)</MicrosoftDotNetArcadeSdkVersion>"
  if [[ $arcadeSdkLine =~ $arcadeSdkPattern ]]; then
    export ARCADE_BOOTSTRAP_VERSION=${BASH_REMATCH[1]}

    export SOURCE_BUILT_SDK_ID_ARCADE=Microsoft.DotNet.Arcade.Sdk
    export SOURCE_BUILT_SDK_VERSION_ARCADE=$ARCADE_BOOTSTRAP_VERSION
    export SOURCE_BUILT_SDK_DIR_ARCADE=${NUGET_PACKAGES}BootstrapPackages/microsoft.dotnet.arcade.sdk/$ARCADE_BOOTSTRAP_VERSION
  fi

  # 2. Microsoft.Build.NoTargets
  notargetsSdkLine=$(grep -m 1 'Microsoft.Build.NoTargets' "$repo_root/global.json")
  notargetsSdkPattern="\"Microsoft\\.Build\\.NoTargets\" *: *\"(.*)\""
  if [[ $notargetsSdkLine =~ $notargetsSdkPattern ]]; then
    export NOTARGETS_BOOTSTRAP_VERSION=${BASH_REMATCH[1]}

    export SOURCE_BUILT_SDK_ID_NOTARGETS=Microsoft.Build.NoTargets
    export SOURCE_BUILT_SDK_VERSION_NOTARGETS=$NOTARGETS_BOOTSTRAP_VERSION
    export SOURCE_BUILT_SDK_DIR_NOTARGETS=${NUGET_PACKAGES}BootstrapPackages/microsoft.build.notargets/$NOTARGETS_BOOTSTRAP_VERSION
  fi

  # 3. Microsoft.Build.Traversal
  traversalSdkLine=$(grep -m 1 'Microsoft.Build.Traversal' "$repo_root/global.json")
  traversalSdkPattern="\"Microsoft\\.Build\\.Traversal\" *: *\"(.*)\""
  if [[ $traversalSdkLine =~ $traversalSdkPattern ]]; then
    export TRAVERSAL_BOOTSTRAP_VERSION=${BASH_REMATCH[1]}

    export SOURCE_BUILT_SDK_ID_TRAVERSAL=Microsoft.Build.Traversal
    export SOURCE_BUILT_SDK_VERSION_TRAVERSAL=$TRAVERSAL_BOOTSTRAP_VERSION
    export SOURCE_BUILT_SDK_DIR_TRAVERSAL=${NUGET_PACKAGES}BootstrapPackages/microsoft.build.traversal/$TRAVERSAL_BOOTSTRAP_VERSION
  fi

  echo "Found bootstrap versions: SDK $SDK_VERSION, Arcade $ARCADE_BOOTSTRAP_VERSION, NoTargets $NOTARGETS_BOOTSTRAP_VERSION and Traversal $TRAVERSAL_BOOTSTRAP_VERSION"

  # toolset prep steps
  source "$repo_root/eng/common/tools.sh"
  local previous_pipelines_log=$pipelines_log
  pipelines_log=false

  InitializeBuildTool

  initSourceOnlyBinaryLog=""
  if [[ "$binary_log" == true ]]; then
    initSourceOnlyBinaryLog="/bl:\"$log_dir/init-source-only.binlog\""
  fi

  "$_InitializeBuildTool" build-server shutdown --msbuild
  MSBuild "$repo_root/eng/init-source-only.proj" $initSourceOnlyBinaryLog "${properties[@]}"
  # kill off the MSBuild server so that on future invocations we pick up our custom SDK Resolver
  "$_InitializeBuildTool" build-server shutdown --msbuild

  # Point MSBuild to the custom SDK resolvers folder, so it will pick up our custom SDK Resolver
  export MSBUILDADDITIONALSDKRESOLVERSFOLDER="$repo_root/artifacts/toolset/VSSdkResolvers/"

  local bootstrapArcadeDir=$(cat "$repo_root/artifacts/toolset/bootstrap-sdks.txt" | grep "microsoft.dotnet.arcade.sdk")

  # Set _InitializeToolset so that eng/common/tools.sh doesn't attempt to restore the arcade toolset again.
  _InitializeToolset="${bootstrapArcadeDir}/toolset/Build.proj"
  pipelines_log=$previous_pipelines_log

  echo "Source-only toolset initialization complete"
}
