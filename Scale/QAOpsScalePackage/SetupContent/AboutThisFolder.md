# Installer setup files

Files placed here are available to the installer under `C:\Skyline DataMiner\AppPackages\Installed\<PackageName>.<PackageVersion>\SetupContent`. The Plan test package has no separate setup data here: [QAOpsPackage.cs](../QAOpsPackage.cs) installs the embedded Catalog packages, reconciles the Plan modules, and creates missing fixtures.
