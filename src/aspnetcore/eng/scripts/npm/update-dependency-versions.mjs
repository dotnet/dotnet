import path from 'path';
import fs from 'fs-extra';

export function applyVersions(defaultPackageVersion, workspacePath) {
  // Get the workspace package.json from the provided path
  const workspacePackage = fs.readJsonSync(workspacePath);

  // Get the workspace directory
  const workspaceDir = path.dirname(workspacePath);

  // Validate and throw if the arguments are not provided
  if (!workspacePath) {
    throw new Error('The workspace path was not provided.');
  }

  if (!defaultPackageVersion) {
    throw new Error('The default package version was not provided.');
  }

  const packages = workspacePackage.workspaces;
  const packagesToPack = [];
  for (const pkg of packages) {
    const packagePath = path.resolve(workspaceDir, pkg, 'package.json');
    const packageJson = JSON.parse(fs.readFileSync(packagePath, 'utf-8'));
    if (!packageJson.private) {
      packagesToPack.push([packagePath, packageJson]);
    } else {
      console.log(`Skipping ${packageJson.name} because it is marked as private.`);
    }
  }

  // For each package to be packed, apply the version
  var renames = applyPackageVersion(packagesToPack, defaultPackageVersion);

  updateDependencyVersions(packagesToPack);

  return [packagesToPack, renames];
}

function applyPackageVersion(packagesToPack, defaultPackageVersion) {
  const renames = [];
  for (const [packagePath, packageJson] of packagesToPack) {
    const packageName = packageJson.name;
    const packageVersion = defaultPackageVersion;
    const packageDir = path.dirname(packagePath);

    // Check if the version is already correct
    if (packageJson.version === packageVersion) {
      console.log(`Skipping ${packageName} - version ${packageVersion} already applied.`);
      continue;
    }

    // Make a backup of the package.json
    fs.copyFileSync(packagePath, `${packagePath}.bak`);
    renames.push([`${packagePath}.bak`, packagePath]);

    // Don't use 'npm version' here. It also resolves the dependencies between the workspaces, which fails while only
    // some of them have the new version.
    fs.writeJsonSync(packagePath, { ...packageJson, version: packageVersion }, { spaces: 2 });
    console.log(`Applied version ${packageVersion} to ${packageName} in ${packageDir}...`);
  }

  return renames;
}

// For each package to be packed, update the version for the dependencies that are part of the workspace.
// The packagesToPack are sorted in topological order, which means that the dependencies for a package, will always
// be listed before it in the packagesToPack array.
// We can't use the package.json files to get the dependencies because they have been updated by applyPackageVersion.
// We need to load them from disk instead.
function updateDependencyVersions(packagesToPack) {
  const seenPackagesAndVersions = [];
  for (const [packagePath, _] of packagesToPack) {
    const packageDir = path.dirname(packagePath);
    // Resolve the package again with its contents as they've been updated by applyPackageVersion
    const packageJsonPath = path.resolve(packageDir, 'package.json');
    const packageJson = JSON.parse(fs.readFileSync(packageJsonPath, 'utf-8'));
    seenPackagesAndVersions.push([packagePath, packageJson]);
    const dependencies = packageJson.dependencies;
    let modified = false;
    console.log(`Updating dependencies for package ${packageJson.name} with version ${packageJson.version}...`);
    if (dependencies) {
      for (const dependency of Object.keys(dependencies)) {
        // Find the dependency in packagesToPack, load the package.json and update the dependency version
        const dependencyPackage = seenPackagesAndVersions.find(([_, packageJson]) => packageJson.name === dependency);
        if (dependencyPackage) {
          const dependencyPackagePath = dependencyPackage[0];
          const dependencyPackageJson = JSON.parse(fs.readFileSync(dependencyPackagePath, 'utf-8'));
          const newDependencyVersion = `>=${dependencyPackageJson.version}`;

          // Only update if the dependency version is actually different
          if (dependencies[dependency] !== newDependencyVersion) {
            modified = true;
            dependencies[dependency] = newDependencyVersion;
            console.log(`Updated dependency ${dependency} to ${dependencyPackageJson.version} in ${packageJson.name}.`);
          }
        }
      }
      if (modified) {
        // Write updated package.json to disk
        fs.writeFileSync(packageJsonPath, JSON.stringify(packageJson, null, 2));
        console.log(`Updated package ${packageJson.name} dependencies.`);
      }
    }
  }
}
