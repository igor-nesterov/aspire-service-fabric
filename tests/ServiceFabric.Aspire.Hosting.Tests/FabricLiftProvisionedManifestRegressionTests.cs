using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftProvisionedManifestRegressionTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const string ExpectedCanonicalApplicationManifestXml =
        "<ApplicationManifest xmlns=\"http://schemas.microsoft.com/2011/01/fabric\" ApplicationTypeName=\"MultiImportAppType\" ApplicationTypeVersion=\"1.0.0\">"
        + "<Parameters><Parameter DefaultValue=\"1\" Name=\"AlphaInstanceCount\"></Parameter><Parameter DefaultValue=\"2\" Name=\"ZetaInstanceCount\"></Parameter></Parameters>"
        + "<ServiceManifestImport><ServiceManifestRef ServiceManifestName=\"AlphaService\" ServiceManifestVersion=\"1.0.0\"></ServiceManifestRef></ServiceManifestImport>"
        + "<ServiceManifestImport><ServiceManifestRef ServiceManifestName=\"ZetaService\" ServiceManifestVersion=\"2.0.0\"></ServiceManifestRef></ServiceManifestImport>"
        + "<DefaultServices>"
        + "<Service Name=\"Alpha\"><StatelessService InstanceCount=\"[AlphaInstanceCount]\" ServiceTypeName=\"AlphaType\"><SingletonPartition></SingletonPartition></StatelessService></Service>"
        + "<Service Name=\"Zeta\"><StatelessService InstanceCount=\"[ZetaInstanceCount]\" ServiceTypeName=\"ZetaType\"><SingletonPartition></SingletonPartition></StatelessService></Service>"
        + "</DefaultServices></ApplicationManifest>";

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void ProvisionedManifestHashMatchesIndependentImageBuilderOutputAcrossImportOrdersWithoutMutatingInputs()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var sortedPackage = CreateMultiServicePackage(
            harness.RootDirectory,
            "sorted-pkg",
            unsortedImports: false,
            zetaDefaultValue: "2"
        );
        var unsortedPackage = CreateMultiServicePackage(
            harness.RootDirectory,
            "unsorted-pkg",
            unsortedImports: true,
            zetaDefaultValue: "2"
        );
        var changedPackage = CreateMultiServicePackage(
            harness.RootDirectory,
            "changed-pkg",
            unsortedImports: true,
            zetaDefaultValue: "3"
        );
        var script = BuildHashAndNonMutationScript(sortedPackage, unsortedPackage, changedPackage);

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        var root = doc.RootElement;
        var expectedHash = ComputeIndependentExpectedHash();

        Assert.IsTrue(root.GetProperty("sortedValid").GetBoolean());
        Assert.IsTrue(root.GetProperty("unsortedValid").GetBoolean());
        Assert.AreEqual(1, root.GetProperty("sortedCount").GetInt32());
        Assert.AreEqual("System.String", root.GetProperty("sortedType").GetString());
        Assert.AreEqual(expectedHash, root.GetProperty("sortedHash").GetString());
        Assert.AreEqual(1, root.GetProperty("unsortedCount").GetInt32());
        Assert.AreEqual("System.String", root.GetProperty("unsortedType").GetString());
        Assert.AreEqual(expectedHash, root.GetProperty("unsortedHash").GetString());
        Assert.AreEqual(1, root.GetProperty("changedCount").GetInt32());
        Assert.AreEqual("System.String", root.GetProperty("changedType").GetString());
        Assert.AreNotEqual(expectedHash, root.GetProperty("changedHash").GetString());
        Assert.AreEqual(1, root.GetProperty("serviceCount").GetInt32());
        Assert.AreEqual("System.String", root.GetProperty("serviceType").GetString());
        Assert.AreEqual(64, root.GetProperty("serviceHash").GetString()!.Length);

        Assert.IsTrue(root.GetProperty("sortedDomUnchanged").GetBoolean());
        Assert.IsTrue(root.GetProperty("unsortedDomUnchanged").GetBoolean());
        Assert.IsTrue(root.GetProperty("sortedFilesUnchanged").GetBoolean());
        Assert.IsTrue(root.GetProperty("unsortedFilesUnchanged").GetBoolean());
        CollectionAssert.AreEqual(
            new[] { "ZetaService", "AlphaService" },
            ReadJsonStringArray(root.GetProperty("unsortedImportsBefore"))
        );
        CollectionAssert.AreEqual(
            new[] { "ZetaService", "AlphaService" },
            ReadJsonStringArray(root.GetProperty("unsortedImportsAfter"))
        );

        var provisionedSortedPath = root.GetProperty("provisionedSortedPath").GetString()!;
        var provisionedUnsortedPath = root.GetProperty("provisionedUnsortedPath").GetString()!;
        CollectionAssert.AreEqual(
            File.ReadAllBytes(provisionedSortedPath),
            File.ReadAllBytes(provisionedUnsortedPath)
        );
        CollectionAssert.AreEqual(
            new[] { "AlphaService", "ZetaService" },
            ReadProvisionedImportOrder(provisionedUnsortedPath)
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void RegisteredPackageAssertionAcceptsRealImageBuilderUnsortedOutputAndRejectsMeaningfulTampering()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var unsortedPackage = CreateMultiServicePackage(
            harness.RootDirectory,
            "registered-unsorted-pkg",
            unsortedImports: true,
            zetaDefaultValue: "2"
        );
        var script = BuildRegisteredPackageValidationScript(unsortedPackage);

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        var root = doc.RootElement;
        var expectedHash = ComputeIndependentExpectedHash();

        Assert.AreEqual(1, root.GetProperty("hashCount").GetInt32());
        Assert.AreEqual("System.String", root.GetProperty("hashType").GetString());
        Assert.AreEqual(expectedHash, root.GetProperty("hashValue").GetString());
        Assert.AreEqual(0, root.GetProperty("assertOutputCount").GetInt32());
        Assert.IsTrue(root.GetProperty("sourceUnchanged").GetBoolean());
        Assert.IsTrue(root.GetProperty("uploadedUnchanged").GetBoolean());
        Assert.AreEqual(
            "Registered application manifest differs from the uploaded package.",
            root.GetProperty("parameterTamperError").GetString()
        );
        Assert.AreEqual(
            "Registered application manifest differs from the uploaded package.",
            root.GetProperty("importVersionTamperError").GetString()
        );
        Assert.AreEqual(
            "Provisioned service manifest differs from the uploaded package.",
            root.GetProperty("serviceManifestTamperError").GetString()
        );
        Assert.AreEqual(
            "Provisioned package bytes differ from the uploaded package.",
            root.GetProperty("packageBytesTamperError").GetString()
        );
    }

    private static string ComputeIndependentExpectedHash() =>
        Convert.ToHexString(
            SHA256.HashData(Utf8NoBom.GetBytes(ExpectedCanonicalApplicationManifestXml))
        );

    private static string[] ReadJsonStringArray(JsonElement arrayElement) =>
        arrayElement.EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static string[] ReadProvisionedImportOrder(string provisionedManifestPath)
    {
        var doc = XDocument.Load(provisionedManifestPath);
        XNamespace ns = "http://schemas.microsoft.com/2011/01/fabric";
        return doc.Descendants(ns + "ServiceManifestRef")
            .Select(element => (string)element.Attribute("ServiceManifestName")!)
            .ToArray();
    }

    private static string CreateMultiServicePackage(
        string rootDirectory,
        string folderName,
        bool unsortedImports,
        string zetaDefaultValue
    )
    {
        var packageDir = Path.Combine(rootDirectory, folderName);
        Directory.CreateDirectory(packageDir);

        var manifestXml = unsortedImports
            ? BuildUnsortedApplicationManifestXml(zetaDefaultValue)
            : BuildSortedApplicationManifestXml(zetaDefaultValue);
        File.WriteAllText(
            Path.Combine(packageDir, "ApplicationManifest.xml"),
            manifestXml,
            Utf8NoBom
        );

        WriteServicePackage(
            packageDir,
            serviceName: "AlphaService",
            version: "1.0.0",
            serviceTypeName: "AlphaType",
            includeConfigPackage: true
        );
        WriteServicePackage(
            packageDir,
            serviceName: "ZetaService",
            version: "2.0.0",
            serviceTypeName: "ZetaType",
            includeConfigPackage: false
        );
        return packageDir;
    }

    private static void WriteServicePackage(
        string packageDir,
        string serviceName,
        string version,
        string serviceTypeName,
        bool includeConfigPackage
    )
    {
        var serviceDir = Path.Combine(packageDir, serviceName);
        var codeDir = Path.Combine(serviceDir, "Code");
        Directory.CreateDirectory(codeDir);
        File.WriteAllText(
            Path.Combine(codeDir, "entry.cmd"),
            $"@echo {serviceName}\r\n",
            Utf8NoBom
        );

        var configSection = string.Empty;
        if (includeConfigPackage)
        {
            var configDir = Path.Combine(serviceDir, "Config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(
                Path.Combine(configDir, "Settings.xml"),
                """
                <?xml version="1.0" encoding="utf-8"?>
                <Settings xmlns="http://schemas.microsoft.com/2011/01/fabric" />
                """,
                Utf8NoBom
            );
            configSection = $"\r\n  <ConfigPackage Name=\"Config\" Version=\"{version}\" />";
        }

        var serviceManifestXml = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ServiceManifest Name="{{serviceName}}" Version="{{version}}" xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <ServiceTypes>
                <StatelessServiceType ServiceTypeName="{{serviceTypeName}}" UseImplicitHost="true" />
              </ServiceTypes>
              <CodePackage Name="Code" Version="{{version}}">
                <EntryPoint>
                  <ExeHost>
                    <Program>entry.cmd</Program>
                  </ExeHost>
                </EntryPoint>
              </CodePackage>{{configSection}}
            </ServiceManifest>
            """;
        File.WriteAllText(
            Path.Combine(serviceDir, "ServiceManifest.xml"),
            serviceManifestXml,
            Utf8NoBom
        );
    }

    private static string BuildSortedApplicationManifestXml(string zetaDefaultValue) =>
        $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ApplicationManifest ApplicationTypeName="MultiImportAppType" ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <Parameters>
                <Parameter Name="AlphaInstanceCount" DefaultValue="1" />
                <Parameter Name="ZetaInstanceCount" DefaultValue="{{zetaDefaultValue}}" />
              </Parameters>
              <ServiceManifestImport>
                <ServiceManifestRef ServiceManifestName="AlphaService" ServiceManifestVersion="1.0.0" />
              </ServiceManifestImport>
              <ServiceManifestImport>
                <ServiceManifestRef ServiceManifestName="ZetaService" ServiceManifestVersion="2.0.0" />
              </ServiceManifestImport>
              <DefaultServices>
                <Service Name="Alpha">
                  <StatelessService ServiceTypeName="AlphaType" InstanceCount="[AlphaInstanceCount]">
                    <SingletonPartition />
                  </StatelessService>
                </Service>
                <Service Name="Zeta">
                  <StatelessService ServiceTypeName="ZetaType" InstanceCount="[ZetaInstanceCount]">
                    <SingletonPartition />
                  </StatelessService>
                </Service>
              </DefaultServices>
            </ApplicationManifest>
            """;

    private static string BuildUnsortedApplicationManifestXml(string zetaDefaultValue) =>
        $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <ApplicationManifest ApplicationTypeName="MultiImportAppType" ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <Parameters>
                <Parameter Name="ZetaInstanceCount" DefaultValue="{{zetaDefaultValue}}" />
                <Parameter Name="AlphaInstanceCount" DefaultValue="1" />
              </Parameters>
              <ServiceManifestImport>
                <ServiceManifestRef ServiceManifestName="ZetaService" ServiceManifestVersion="2.0.0" />
              </ServiceManifestImport>
              <ServiceManifestImport>
                <ServiceManifestRef ServiceManifestName="AlphaService" ServiceManifestVersion="1.0.0" />
              </ServiceManifestImport>
              <DefaultServices>
                <Service Name="Zeta">
                  <StatelessService ServiceTypeName="ZetaType" InstanceCount="[ZetaInstanceCount]">
                    <SingletonPartition />
                  </StatelessService>
                </Service>
                <Service Name="Alpha">
                  <StatelessService ServiceTypeName="AlphaType" InstanceCount="[AlphaInstanceCount]">
                    <SingletonPartition />
                  </StatelessService>
                </Service>
              </DefaultServices>
            </ApplicationManifest>
            """;

    private static string BuildHashAndNonMutationScript(
        string sortedPackage,
        string unsortedPackage,
        string changedPackage
    ) =>
        $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $install = Resolve-FabricLiftSdkInstall
            Import-FabricLiftServiceFabricModule
            $sortedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath '{{sortedPackage}}')
            $unsortedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath '{{unsortedPackage}}')

            $ibExe = Join-Path $install.CodePath 'ImageBuilder.exe'
            $xsdPath = Join-Path $install.CodePath 'ServiceFabricServiceModel.xsd'

            function Invoke-LocalImageBuilder([string]$pkgPath, [string]$storeName, [string]$imageId) {
                $storeRoot = Join-Path $env:TEMP $storeName
                $workDir = Join-Path $env:TEMP "$storeName-work"
                [void](New-Item -ItemType Directory -Path $storeRoot, $workDir)
                $imageName = "FabricLift/$imageId"
                $treeHash = Get-FabricLiftDirectoryHash $pkgPath
                Publish-FabricLiftImagePackage $storeRoot $imageName $pkgPath $treeHash
                & $ibExe "/schemaPath:$xsdPath" "/workingDir:$workDir" "/operation:BuildApplicationType" "/storeRoot:file:$storeRoot" "/buildPath:$imageName" | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "ImageBuilder.exe failed for $storeName with exit code $LASTEXITCODE." }
                Join-Path $storeRoot 'Store\MultiImportAppType\ApplicationManifest.1.0.0.xml'
            }

            $sortedDirBefore = Get-FabricLiftDirectoryHash '{{sortedPackage}}'
            $unsortedDirBefore = Get-FabricLiftDirectoryHash '{{unsortedPackage}}'

            $provisionedSortedPath = Invoke-LocalImageBuilder '{{sortedPackage}}' 'ib-store-sorted' ('1' * 32)
            $provisionedUnsortedPath = Invoke-LocalImageBuilder '{{unsortedPackage}}' 'ib-store-unsorted' ('2' * 32)

            $sortedXml = Read-FabricLiftXmlFile (Join-Path '{{sortedPackage}}' 'ApplicationManifest.xml')
            $unsortedXml = Read-FabricLiftXmlFile (Join-Path '{{unsortedPackage}}' 'ApplicationManifest.xml')
            $changedXml = Read-FabricLiftXmlFile (Join-Path '{{changedPackage}}' 'ApplicationManifest.xml')
            $serviceXml = Read-FabricLiftXmlFile (Join-Path '{{unsortedPackage}}' 'AlphaService\ServiceManifest.xml')

            $sortedOuterBefore = $sortedXml.OuterXml
            $unsortedOuterBefore = $unsortedXml.OuterXml
            $xpath = '*[local-name()="ServiceManifestImport"]/*[local-name()="ServiceManifestRef"]'
            $unsortedImportsBefore = @($unsortedXml.DocumentElement.SelectNodes($xpath) | ForEach-Object { $_.GetAttribute('ServiceManifestName') })

            $sortedOut = @(Get-FabricLiftProvisionedManifestHash $sortedXml 'ApplicationManifestType' $install.CodePath)
            $unsortedOut = @(Get-FabricLiftProvisionedManifestHash $unsortedXml 'ApplicationManifestType' $install.CodePath)
            $changedOut = @(Get-FabricLiftProvisionedManifestHash $changedXml 'ApplicationManifestType' $install.CodePath)
            $serviceOut = @(Get-FabricLiftProvisionedManifestHash $serviceXml 'ServiceManifestType' $install.CodePath)

            $unsortedImportsAfter = @($unsortedXml.DocumentElement.SelectNodes($xpath) | ForEach-Object { $_.GetAttribute('ServiceManifestName') })
            $payload = [ordered]@{
                sortedValid = $sortedValid
                unsortedValid = $unsortedValid
                sortedCount = $sortedOut.Count
                sortedType = if ($sortedOut.Count -ge 1 -and $null -ne $sortedOut[0]) { $sortedOut[0].GetType().FullName } else { 'null' }
                sortedHash = if ($sortedOut.Count -ge 1) { [string]$sortedOut[0] } else { '' }
                unsortedCount = $unsortedOut.Count
                unsortedType = if ($unsortedOut.Count -ge 1 -and $null -ne $unsortedOut[0]) { $unsortedOut[0].GetType().FullName } else { 'null' }
                unsortedHash = if ($unsortedOut.Count -ge 1) { [string]$unsortedOut[0] } else { '' }
                changedCount = $changedOut.Count
                changedType = if ($changedOut.Count -ge 1 -and $null -ne $changedOut[0]) { $changedOut[0].GetType().FullName } else { 'null' }
                changedHash = if ($changedOut.Count -ge 1) { [string]$changedOut[0] } else { '' }
                serviceCount = $serviceOut.Count
                serviceType = if ($serviceOut.Count -ge 1 -and $null -ne $serviceOut[0]) { $serviceOut[0].GetType().FullName } else { 'null' }
                serviceHash = if ($serviceOut.Count -ge 1) { [string]$serviceOut[0] } else { '' }
                sortedDomUnchanged = ($sortedXml.OuterXml -ceq $sortedOuterBefore)
                unsortedDomUnchanged = ($unsortedXml.OuterXml -ceq $unsortedOuterBefore)
                sortedFilesUnchanged = ((Get-FabricLiftDirectoryHash '{{sortedPackage}}') -ceq $sortedDirBefore)
                unsortedFilesUnchanged = ((Get-FabricLiftDirectoryHash '{{unsortedPackage}}') -ceq $unsortedDirBefore)
                unsortedImportsBefore = $unsortedImportsBefore
                unsortedImportsAfter = $unsortedImportsAfter
                provisionedSortedPath = $provisionedSortedPath
                provisionedUnsortedPath = $provisionedUnsortedPath
            }
            [Console]::Out.Write((ConvertTo-Json $payload -Depth 5 -Compress))
            """;

    private static string BuildRegisteredPackageValidationScript(string unsortedPackage) =>
        $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $install = Resolve-FabricLiftSdkInstall
            Import-FabricLiftServiceFabricModule

            $storeRoot = Join-Path $env:TEMP 'ib-registered-store'
            $workDir = Join-Path $env:TEMP 'ib-registered-work'
            [void](New-Item -ItemType Directory -Path $storeRoot, $workDir)

            $imageName = 'FabricLift/' + ('a' * 32)
            $sourceTreeHash = Get-FabricLiftDirectoryHash '{{unsortedPackage}}'
            Publish-FabricLiftImagePackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash

            $ibExe = Join-Path $install.CodePath 'ImageBuilder.exe'
            $xsdPath = Join-Path $install.CodePath 'ServiceFabricServiceModel.xsd'
            & $ibExe "/schemaPath:$xsdPath" "/workingDir:$workDir" "/operation:BuildApplicationType" "/storeRoot:file:$storeRoot" "/buildPath:$imageName" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "ImageBuilder.exe failed with exit code $LASTEXITCODE." }

            $provisionedAppPath = Join-Path $storeRoot 'Store\MultiImportAppType\ApplicationManifest.1.0.0.xml'
            $validRegisteredXml = [IO.File]::ReadAllText($provisionedAppPath)
            $script:simulatedRegisteredXml = $validRegisteredXml

            # Simulate only the cluster query cmdlet using real ImageBuilder output; never touch a live cluster.
            function Get-ServiceFabricApplicationManifest {
                param([string]$ApplicationTypeName, [string]$ApplicationTypeVersion, [int]$TimeoutSec)
                if ($ApplicationTypeName -cne 'MultiImportAppType' -or $ApplicationTypeVersion -cne '1.0.0' -or $TimeoutSec -le 0) {
                    throw 'Unexpected application manifest query arguments.'
                }
                $script:simulatedRegisteredXml
            }

            $identity = Get-FabricLiftApplicationManifestIdentity '{{unsortedPackage}}'
            $sourceManifest = Read-FabricLiftXmlFile (Join-Path '{{unsortedPackage}}' 'ApplicationManifest.xml')
            $hashOut = @(Get-FabricLiftProvisionedManifestHash $sourceManifest 'ApplicationManifestType' $install.CodePath)
            $deadline = [DateTime]::UtcNow.AddMinutes(5)

            $assertOut = @(Assert-FabricLiftRegisteredPackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash $identity $deadline $hashOut[0])
            $sourceUnchanged = ((Get-FabricLiftDirectoryHash '{{unsortedPackage}}') -ceq $sourceTreeHash)
            $uploadedUnchanged = ((Get-FabricLiftDirectoryHash (Join-Path $storeRoot $imageName)) -ceq $sourceTreeHash)

            function Get-AssertionFailureMessage([scriptblock]$action) {
                try {
                    & $action
                } catch [InvalidOperationException] {
                    return $_.Exception.Message
                }
                throw 'Expected Assert-FabricLiftRegisteredPackage to reject tampered content.'
            }

            $script:simulatedRegisteredXml = $validRegisteredXml.Replace('DefaultValue="2"', 'DefaultValue="9"')
            $parameterTamperError = Get-AssertionFailureMessage {
                [void](Assert-FabricLiftRegisteredPackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash $identity $deadline $hashOut[0])
            }

            $script:simulatedRegisteredXml = $validRegisteredXml.Replace('ServiceManifestVersion="2.0.0"', 'ServiceManifestVersion="2.0.1"')
            $importVersionTamperError = Get-AssertionFailureMessage {
                [void](Assert-FabricLiftRegisteredPackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash $identity $deadline $hashOut[0])
            }
            $script:simulatedRegisteredXml = $validRegisteredXml

            $provisionedZetaManifest = Join-Path $storeRoot 'Store\MultiImportAppType\ZetaService.Manifest.2.0.0.xml'
            $originalZetaBytes = [IO.File]::ReadAllBytes($provisionedZetaManifest)
            $tamperedZetaXml = [IO.File]::ReadAllText($provisionedZetaManifest).Replace('<Program>entry.cmd</Program>', '<Program>tampered.cmd</Program>')
            [IO.File]::WriteAllText($provisionedZetaManifest, $tamperedZetaXml, (New-Object Text.UTF8Encoding($false)))
            $serviceManifestTamperError = Get-AssertionFailureMessage {
                [void](Assert-FabricLiftRegisteredPackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash $identity $deadline $hashOut[0])
            }
            [IO.File]::WriteAllBytes($provisionedZetaManifest, $originalZetaBytes)

            $provisionedAlphaEntry = Join-Path $storeRoot 'Store\MultiImportAppType\AlphaService.Code.1.0.0\entry.cmd'
            [IO.File]::WriteAllText($provisionedAlphaEntry, "@echo tampered`r`n", (New-Object Text.UTF8Encoding($false)))
            $packageBytesTamperError = Get-AssertionFailureMessage {
                [void](Assert-FabricLiftRegisteredPackage $storeRoot $imageName '{{unsortedPackage}}' $sourceTreeHash $identity $deadline $hashOut[0])
            }

            $payload = [ordered]@{
                hashCount = $hashOut.Count
                hashType = if ($hashOut.Count -ge 1 -and $null -ne $hashOut[0]) { $hashOut[0].GetType().FullName } else { 'null' }
                hashValue = if ($hashOut.Count -ge 1) { [string]$hashOut[0] } else { '' }
                assertOutputCount = $assertOut.Count
                sourceUnchanged = $sourceUnchanged
                uploadedUnchanged = $uploadedUnchanged
                parameterTamperError = $parameterTamperError
                importVersionTamperError = $importVersionTamperError
                serviceManifestTamperError = $serviceManifestTamperError
                packageBytesTamperError = $packageBytesTamperError
            }
            [Console]::Out.Write((ConvertTo-Json $payload -Depth 4 -Compress))
            """;
}
