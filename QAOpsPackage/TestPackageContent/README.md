# MediaOps Plan QAOps test content

This directory packages and runs the MSTest suite from [DevPack.Tests](../../DevPack.Tests/). Its project references [DevPack.UnitTesting](../../DevPack.UnitTesting/) for simulation support. The test cases live in `DevPack.Tests`; there is no separate QAOps copy to maintain.

## From build output to test results

1. The test project's post-build target copies the test DLL and dependencies to `TestHarvesting/postbuild.generated/<project>/` during the QAOps build. Unit-only and legacy CI builds redirect harvesting to the runner's temporary directory.
2. [TestDiscovery.ps1](TestHarvesting/TestDiscovery.ps1) replaces `TestHarvesting/tests.generated/` with a copy of that output. It fails if the post-build directory is missing. This is a file copy; it does not enumerate MSTest cases. Do not commit generated output.
3. On the QAOps target, [`PerformPackageInstallation=true`](qaops.config.xml) runs the [installer](../QAOpsPackage.cs) before the PowerShell pipeline. It deploys the full Catalog-selected Plan solution with its prerequisites, reconciles the four Plan DOM modules, and creates only missing shared fixtures. See the [QAOps setup order](../README.md#execution-and-package-contents) for the `2.0.X` schema requirements.
4. [2.TestPackageExecution.ps1](TestPackagePipeline/2.TestPackageExecution.ps1) passes the harvested `Skyline.DataMiner.Dev.Utils.Solutions.MediaOps.Plan.Tests.dll` to `Invoke-DotNetTestAndPublishResults`. Look for the expected cases in `mediaops-plan-integration-tests.trx`. The numbered setup and finalize scripts do not provision or remove these fixtures.

Legacy integration runs use the installer but run VSTest directly on the Windows runner. See [CI test results](../../README.md#test-results) for each backend's GitHub artifact and the source SHA.
