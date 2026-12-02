# Building the MediaOps Plan test package

The [package project](QAOpsPackage.csproj) builds the `DevPack.Tests` suite and packages it with its dependencies and the Plan installer. Use Windows with the [repository build prerequisites](../README.md#prerequisites) and a .NET 10 SDK, as used in CI.

1. In Visual Studio, open **Manage User Secrets** for `QAOpsPackage`. Set `skyline:sdk:dataminertoken` to an organization key that can download the items in [CatalogReferences.xml](PackageContent/CatalogReferences.xml).
2. From the repository root, restore the test project:

   ```powershell
   dotnet restore DevPack.Tests/Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Tests.csproj -p:Configuration=Release
   ```

3. Build the package:

   ```powershell
   dotnet build QAOpsPackage/QAOpsPackage.csproj -c Release
   ```

4. Locate `QAOpsPackage.<version>.dmtest` under `QAOpsPackage/bin/Release/`. Use the artifact from this build when checking [test harvesting and execution](TestPackageContent/README.md).

Building the package does not publish it. [CatalogInformation/manifest.yml](CatalogInformation/manifest.yml) identifies the Catalog item. QAOps CI submits the `.dmtest` directly; legacy CI builds with `-p:DataMinerType=Package` and deploys a `.dmapp` through the volatile Catalog. See the [package setup order](README.md#execution-and-package-contents) and [regression configuration](../README.md#ci-execution).
