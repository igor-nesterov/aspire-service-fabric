using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Aspire.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftDedicatedRuntimeRealityTests
{
    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementWaitsForPinnedProcessAndItsSocketBeforeRemoval()
    {
        var result = RunRealityLifecycle(
            """
            $script:sleeps = 0
            function Start-Sleep {
                param($Milliseconds)
                $script:sleeps++
                if (($script:calls -join ',') -cne 'configure,start,stop' -or -not $script:lockHeld) {
                    throw 'Wait must precede native removal and hold the host mutex.'
                }
            }
            function Get-Process {
                param($ErrorAction)
                if ($script:status -ceq 'Running' -or ($script:calls -contains 'stop' -and $script:sleeps -eq 0)) {
                    [pscustomobject]@{ Id = 101; ProcessName = 'Fabric' }
                }
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running' -or ($script:calls -contains 'stop' -and $script:sleeps -lt 2)) {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; OwningProcess = 101; State = 'Listen'; CreationTime = $secondFloor.AddSeconds(1) }
                }
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $null = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($script:sleeps -ne 2) { throw 'Expected to wait for both pinned blockers.' }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRefusesUnpinnedSocketAfterStopBeforeNativeRemoval()
    {
        var result = RunRealityLifecycle(
            """
            function Start-Sleep { throw 'Unexpected wait for an unpinned socket.' }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Stopped' -and $script:calls -contains 'stop') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; RemoteAddress = '127.0.0.1'; RemotePort = 57909; OwningProcess = 0; State = 'TimeWait' }
                }
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19002.'
            Assert-Calls 'configure,start,stop'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRefusesReusedProcessIdWithoutWaiting()
    {
        var result = RunRealityLifecycle(
            """
            $getProcess = ${function:Get-FabricLiftSocketProcess}
            function Get-FabricLiftSocketProcess {
                param($Id, $Cache)
                $process = & $getProcess $Id $Cache
                if ($Id -eq 101 -and $script:status -ceq 'Stopped') {
                    $process.CreationDate = $process.CreationDate.AddSeconds(1)
                }
                return $process
            }
            function Get-Process {
                param($ErrorAction)
                if ($script:status -ceq 'Running' -or $script:calls -contains 'stop') {
                    [pscustomobject]@{ Id = 101; ProcessName = 'Fabric' }
                }
            }
            function Start-Sleep { throw 'Unexpected wait on a reused process ID.' }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Unproven Service Fabric process remains after stop.'
            Assert-Calls 'configure,start,stop'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementWaitsForOnlyPreviouslyAttributedTimeWaitRowsToDisappear()
    {
        var result = RunRealityLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $script:drainReads = 0
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; RemoteAddress = '0.0.0.0'; RemotePort = 0; OwningProcess = 4; State = 'Listen'; CreationTime = $secondFloor }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; RemoteAddress = '127.0.0.1'; RemotePort = 57909; OwningProcess = 4; State = 'Established'; CreationTime = $secondFloor }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 57909; RemoteAddress = '127.0.0.1'; RemotePort = 19001; OwningProcess = 4; State = 'Established'; CreationTime = $secondFloor }
                } elseif (++$script:drainReads -eq 1) {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; RemoteAddress = '127.0.0.1'; RemotePort = 57909; OwningProcess = 0; State = 'TimeWait' }
                }
            }
            $state = Get-FabricLiftDedicatedState
            $state.leaseSockets = @("127.0.0.1:19001:$($secondFloor.Ticks)")
            $script:state = ConvertTo-FabricLiftJson $state
            $request.overwrite = 'force'
            $null = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($script:drainReads -lt 2) { throw 'Fresh allocation ignored an occupied port.' }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementDrainsNewLoopbackTimeWaitAndPinnedKernelLeaseBeforeRemoval()
    {
        var result = RunRealityLifecycle(
            """
            $script:sleeps = 0
            $zeroFileTime = [DateTime]::FromFileTime(0)
            function Start-Sleep {
                if (($script:calls -join ',') -cne 'configure,start,stop' -or -not $script:lockHeld) {
                    throw 'Drain must wait after stop and before removal while holding the mutex.'
                }
                $script:sleeps++
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19000; OwningProcess = 102; State = 'Listen'; CreationTime = $secondFloor }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; OwningProcess = 101; State = 'Listen'; CreationTime = $secondFloor }
                } elseif ($script:calls -contains 'stop' -and $script:sleeps -eq 0) {
                    # A readiness connection closed during stop never appeared in the pre-stop snapshot.
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19000; RemoteAddress = '127.0.0.1'; RemotePort = 57909; OwningProcess = 0; State = 'TimeWait'; CreationTime = $zeroFileTime }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; RemoteAddress = '127.0.0.2'; RemotePort = 57910; OwningProcess = 0; State = 'TimeWait' }
                }
                if ($script:status -ceq 'Running' -or ($script:calls -contains 'stop' -and $script:sleeps -lt 2)) {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; OwningProcess = 4; State = 'Listen'; CreationTime = $secondFloor }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19001; RemoteAddress = '127.0.0.1'; RemotePort = 57911; OwningProcess = 4; State = 'Established'; CreationTime = $secondFloor }
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 57911; RemoteAddress = '127.0.0.1'; RemotePort = 19001; OwningProcess = 4; State = 'Established'; CreationTime = $secondFloor }
                }
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            $null = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($script:sleeps -ne 2) { throw 'Expected both transient snapshots to block removal.' }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow("127.0.0.2", "127.0.0.1", 0, "TimeWait", false)]
    [DataRow("127.0.0.1", "192.0.2.1", 0, "TimeWait", false)]
    [DataRow("127.0.0.1", "127.0.0.1", 0, "TimeWait", true)]
    [DataRow("127.0.0.1", "127.0.0.1", 0, "Listen", false)]
    [DataRow("127.0.0.1", "127.0.0.1", 4, "Listen", false)]
    public void DedicatedRetirementRefusesForeignSocketOnPreviouslyPinnedPort(
        string address,
        string peer,
        int owner,
        string state,
        bool hasCreationTime
    )
    {
        var result = RunRealityLifecycle(
            $$"""
            function Start-Sleep { throw 'Unexpected wait for a foreign socket.' }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; OwningProcess = 101; State = 'Listen'; CreationTime = $secondFloor }
                } elseif ($script:calls -contains 'stop') {
                    [pscustomobject]@{ LocalAddress = '{{address}}'; LocalPort = 19002; RemoteAddress = '{{peer}}'; RemotePort = 57909; OwningProcess = {{owner}}; State = '{{state}}'
                        CreationTime = {{(
                hasCreationTime ? "$secondFloor.AddSeconds(1)" : "[DateTime]::FromFileTimeUtc(0)"
            )}} }
                }
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19002.'
            Assert-Calls 'configure,start,stop'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRequiresCleanPortsAgainAfterSealing()
    {
        var result = RunRealityLifecycle(
            """
            $script:stoppedReads = 0
            function Start-Sleep { throw 'Final proof must refuse instead of waiting.' }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; OwningProcess = 101; State = 'Listen'; CreationTime = $secondFloor }
                } elseif ($script:calls -contains 'stop' -and ++$script:stoppedReads -eq 2) {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19002; RemoteAddress = '127.0.0.1'; RemotePort = 57909; OwningProcess = 0; State = 'TimeWait'; CreationTime = [DateTime]::FromFileTimeUtc(0) }
                }
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Fresh allocation conflicts with host-bound port 19002.'
            Assert-Calls 'configure,start,stop'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRejectsNativeInstallerSelectionInTargetInformation()
    {
        var result = RunRealityLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $data = $script:runtime.FabricDataRoot
            $manifest = [Security.SecurityElement]::Escape((Join-Path $data 'clusterManifest.xml'))
            $setupPath = Join-Path $data 'TargetInformation.xml'
            $nativeInstall = "<TargetInformation><TargetInstallation ClusterManifestLocation='$manifest' TargetVersion='11.3.365.1' UpgradeEntryPointExe='FabricSetup.exe' UpgradeEntryPointExeParameters='/operation:Install' /></TargetInformation>"
            Write-FabricLiftUtf8File $setupPath $nativeInstall -CreateNew
            $null = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start'
            $setup = "<TargetInformation><TargetInstallation ClusterManifestLocation='$manifest' MSILocation='C:\outside\foreign.msi' /></TargetInformation>"
            Write-FabricLiftUtf8File $setupPath $setup
            $request.overwrite = 'force'
            Assert-Rejected 'Native node configuration has pending or unproven setup metadata.'
            Assert-Calls 'configure,start'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NativeRuntimeGroupScopeDoesNotExtendToParentsOrAllowAllowedUsersWrites()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            $groups = @{ Administrators = 'S-1-5-21-11-22-33-1003'; AllowedUsers = 'S-1-5-21-11-22-33-1004' }
            $good = [Security.AccessControl.RawSecurityDescriptor]::new(
                "O:BAD:PAI(A;OICI;FA;;;BA)(A;OICIIO;GA;;;$($groups.Administrators))(A;;FA;;;$($groups.Administrators))(A;OICIIO;GXGR;;;$($groups.AllowedUsers))")
            $bad = [Security.AccessControl.RawSecurityDescriptor]::new(
                "O:BAD:PAI(A;OICI;FA;;;BA)(A;OICIIO;GA;;;$($groups.AllowedUsers))")
            if (-not (Test-FabricLiftDedicatedAcl $good -Runtime -Groups $groups)) { throw 'Native runtime ACL rejected' }
            if (Test-FabricLiftDedicatedAcl $good -Groups $groups) { throw 'Runtime group can write protected authority' }
            if (Test-FabricLiftDedicatedAcl $bad -Runtime -Groups $groups) { throw 'Inherit-only AllowedUsers write accepted' }
            [Console]::Out.Write('REALITY_OK')
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void DedicatedFreshPhysicalRootsExceedingEightyCharsMustNotProduceInvalidPinnedClusterConfig()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string workRoot = @"C:\DedicatedEnvironments\ServiceFabricHost\Work01";
        const string dataBase = @"C:\DedicatedEnvironments\ServiceFabricHost\Data01";
        const string logBase = @"C:\DedicatedEnvironments\ServiceFabricHost\Logs01";
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder.AddServiceFabricCluster(
            "fabric",
            new ServiceFabricNodeType("Worker", 1)
        );
        var dataError = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.UseDedicatedCluster(workRoot, dataBase, @"C:\FL\Log")
        );
        var logError = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.UseDedicatedCluster(workRoot, @"C:\FL\Data", logBase)
        );
        Assert.AreEqual("dataRoot", dataError.ParamName);
        Assert.AreEqual("logRoot", logError.ParamName);
        Assert.AreEqual(ServiceFabricClusterMode.Observe, cluster.Resource.Mode);
        var boundaryData = @"C:\Fabric Lift\".PadRight(47, 'd');
        var boundaryLog = @"C:\Fabric Lift\".PadRight(47, 'l');
        cluster.UseDedicatedCluster(workRoot, boundaryData, boundaryLog);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $request = [pscustomobject]@{
                operation = 'fresh'
                endpoint = '127.0.0.1:19000'
                workRoot = '{{workRoot}}'
                dataRoot = '{{dataBase}}'
                logRoot = '{{logBase}}'
                nodeTypes = @([pscustomobject]@{ name = 'Worker'; count = 1 })
            }
            $roots = Resolve-FabricLiftOperationRoots $request
            $generation = '0123456789abcdef0123456789abcdef'
            $physicalData = Join-Path $roots.DataRoot $generation
            $physicalLog = Join-Path $roots.LogRoot $generation

            $install = Resolve-FabricLiftSdkInstall
            $validData = Join-Path '{{boundaryData}}' $generation
            $validLog = Join-Path '{{boundaryLog}}' $generation
            foreach ($pair in @(@($physicalData, $validLog), @($validData, $physicalLog))) {
                try {
                    $null = New-FabricLiftConfigObject $install $request.nodeTypes $pair[0] $pair[1] -Dedicated
                    throw 'Invalid dedicated paths produced a config.'
                } catch [InvalidOperationException] {
                    if ($_.Exception.Message -cne 'Dedicated physical data and log roots must be at most 80 characters (47-character bases).') { throw }
                }
            }
            $configJson = [string](ConvertTo-FabricLiftJson (New-FabricLiftConfigObject $install $request.nodeTypes $validData $validLog -Dedicated))

            $dm = [Reflection.Assembly]::LoadFrom($install.DeploymentManagerPath)
            $maxPath = [int]$dm.GetType('Microsoft.ServiceFabric.DeploymentManager.Constants').GetField(
                'FabricDataRootMaxPath',
                [Reflection.BindingFlags]'Public,NonPublic,Static'
            ).GetValue($null)
            $modelBase = $dm.GetType('Microsoft.ServiceFabric.DeploymentManager.Model.StandAloneInstallerJsonModelBase')
            $fromString = $modelBase.GetMethod('GetJsonConfigFromString', [Reflection.BindingFlags]'Public,NonPublic,Static')
            $validateModel = $modelBase.GetMethod('ValidateModel', [Reflection.BindingFlags]'Public,NonPublic,Instance')
            $model = $fromString.Invoke($null, [object[]]@($configJson))
            $modelValid = $false
            $validationError = ''
            try {
                [void]$validateModel.Invoke($model, @())
                $modelValid = $true
            } catch {
                $validationError = if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }
            }

            [Console]::Out.Write((ConvertTo-Json @{
                maxPath = $maxPath
                physicalDataLength = $validData.Length
                physicalLogLength = $validLog.Length
                modelValid = $modelValid
                validationError = $validationError
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(ServiceFabricClusterMode.Fresh, cluster.Resource.Mode);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual(80, doc.RootElement.GetProperty("maxPath").GetInt32());
        Assert.AreEqual(80, doc.RootElement.GetProperty("physicalDataLength").GetInt32());
        Assert.AreEqual(80, doc.RootElement.GetProperty("physicalLogLength").GetInt32());
        Assert.IsTrue(
            doc.RootElement.GetProperty("modelValid").GetBoolean(),
            $"UseDedicatedCluster and FabricLift accepted base roots '{dataBase}'/'{logBase}' whose physical generation paths ({doc.RootElement.GetProperty("physicalDataLength").GetInt32()}/{doc.RootElement.GetProperty("physicalLogLength").GetInt32()} chars) exceed pinned FabricDataRootMaxPath=80 and fail StandAloneInstallerJsonModelBase.ValidateModel(): {doc.RootElement.GetProperty("validationError").GetString()}"
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DocumentedDedicatedParentAndRealServiceFabricRootAclsPassFreshProvisioningAndRetirement()
    {
        var result = RunRealityLifecycle(
            """
            Initialize-NativeAclFixture
            $first = Invoke-FabricLiftRequest $request
            if (-not $first.retirementEligibleAtCompletion) {
                throw 'Real Service Fabric native root ACLs and NETWORK SERVICE runtime folders were marked ineligible for retirement.'
            }
            $closed = Join-Path $script:runtime.FabricDataRoot 'IB\closed'
            Write-FabricLiftUtf8File $closed 'closed file' -CreateNew

            $request.overwrite = 'force'
            $second = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if (-not $second.retirement.nativeRemovalConfirmed -or $second.generationId -ceq $first.generationId) {
                throw 'Dedicated reset did not complete on real Service Fabric root ACLs.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRejectsServiceWriteRightsOutsideNativeRuntimeBranches()
    {
        var result = RunRealityLifecycle(
            """
            Initialize-NativeAclFixture
            $null = Invoke-FabricLiftRequest $request
            $foreign = Join-Path $script:runtime.FabricDataRoot 'UnexpectedSibling'
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1301bf;;;NS)')
            [void][IO.Directory]::CreateDirectory($foreign, $acl)
            $request.overwrite = 'force'
            Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
            Assert-Calls 'configure,start'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementDoesNotInvokeNativeRemovalWhileRuntimeFileHasAnOpenWriter()
    {
        var result = RunRealityLifecycle(
            """
            Initialize-NativeAclFixture
            $null = Invoke-FabricLiftRequest $request
            $runtimeFile = Join-Path $script:runtime.FabricDataRoot 'IB\active'
            $writer = [IO.File]::Open($runtimeFile, 'CreateNew', 'Write', 'ReadWrite, Delete')
            try {
                $request.overwrite = 'force'
                Assert-Rejected 'Dedicated native tree has an unproven link or protection.'
                Assert-Calls 'configure,start,stop'
                if (-not (Test-FabricLiftDedicatedAcl (Get-FabricLiftDedicatedSecurityDescriptor $runtimeFile))) {
                    throw 'Retirement did not reach the open file and revoke inherited service write access.'
                }
            } finally {
                $writer.Dispose()
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementRetriesExclusiveSealWhenTheFileUserAlreadyClosed()
    {
        var result = RunRealityLifecycle(
            """
            Initialize-NativeAclFixture
            $null = Invoke-FabricLiftRequest $request
            $runtimeFile = Join-Path $script:runtime.FabricDataRoot 'IB\closing'
            Write-FabricLiftUtf8File $runtimeFile 'closed file' -CreateNew
            $script:attempts = 0
            $protect = ${function:Protect-FabricLiftNativeEntry}
            function Protect-FabricLiftNativeEntry {
                param($Path, $Directory, [switch]$Link, $ExpectedId, [switch]$ServiceOwner, [switch]$RequireQuiescence, $Groups)
                if ($Path -ceq $runtimeFile) {
                    $script:attempts++
                    if (($script:calls -join ',') -cne 'configure,start,stop' -or -not $script:lockHeld -or
                        -not $RequireQuiescence) { throw 'Expected exclusive seal before removal under the mutex.' }
                    if ($script:attempts -eq 1) {
                        # By the time ReadUsers runs, no process holds this file.
                        throw [ComponentModel.Win32Exception]::new(32)
                    }
                }
                & $protect @PSBoundParameters
            }
            function Start-Sleep { param($Milliseconds) }

            $request.overwrite = 'force'
            $result = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($script:attempts -ne 2 -or -not $result.retirement.nativeRemovalConfirmed) {
                throw 'Removal must follow a successful retry of the exclusive seal.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedRetirementWaitsForPinnedDataWriterButPreservesOpenLog()
    {
        var result = RunRealityLifecycle(
            """
            Initialize-NativeAclFixture
            $null = Invoke-FabricLiftRequest $request
            $dataFile = Join-Path $script:runtime.FabricDataRoot 'IB\active'
            $logFile = Join-Path $script:runtime.FabricLogRoot 'native.log'
            $dataWriter = [IO.File]::Open($dataFile, 'CreateNew', 'Write', 'ReadWrite, Delete')
            $logWriter = [IO.File]::Open($logFile, 'Open', 'Write', 'ReadWrite, Delete')
            $getProcess = ${function:Get-FabricLiftSocketProcess}
            function Get-FabricLiftSocketProcess {
                param($Id, $Cache)
                if ($Id -eq $PID) {
                    return [pscustomobject]@{ ProcessId = $PID; ParentProcessId = 100
                        ExecutablePath = Join-Path $nativeCode 'FabricGateway.exe'; CreationDate = $secondFloor }
                }
                return & $getProcess $Id $Cache
            }
            function Get-NetTCPConnection {
                param($ErrorAction)
                if ($script:status -ceq 'Running') {
                    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 19000; OwningProcess = $PID; State = 'Listen'; CreationTime = $secondFloor }
                }
            }
            $script:sleeps = 0
            function Start-Sleep {
                param($Milliseconds)
                if (($script:calls -join ',') -cne 'configure,start,stop' -or -not $script:lockHeld) {
                    throw 'Wait must precede native removal and hold the host mutex.'
                }
                $script:sleeps++
                $dataWriter.Dispose()
            }
            try {
                $request.overwrite = 'force'
                $null = Invoke-FabricLiftRequest $request
                Assert-Calls 'configure,start,stop,remove,configure,start'
                if ($script:sleeps -ne 1 -or -not $logWriter.CanWrite -or -not (Test-Path -LiteralPath $logFile)) {
                    throw 'Expected only the pinned data writer to drain, with the log preserved.'
                }
            } finally {
                $dataWriter.Dispose()
                $logWriter.Dispose()
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ConfinedNodeLinksAreRecognizedWithoutFollowingExternalOrChainedReparseTargets()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $protectedBase = Join-Path $env:TEMP ("fl-link-real-" + [guid]::NewGuid().ToString('N'))
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
            [void][IO.Directory]::CreateDirectory($protectedBase, $acl)

            $externalBase = Join-Path $env:TEMP ("fl-link-ext-" + [guid]::NewGuid().ToString('N'))
            $untrustedAcl = [Security.AccessControl.DirectorySecurity]::new()
            $untrustedAcl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;BU)')
            [void][IO.Directory]::CreateDirectory($externalBase, $untrustedAcl)
            [IO.File]::WriteAllText((Join-Path $externalBase 'untrusted.txt'), 'outside')

            try {
                $topo = New-FabricLiftExpectedTopology @([pscustomobject]@{ name = 'Worker'; count = 1 })

                $confinedRoot = Join-Path $protectedBase 'confined-gen'
                $confinedTarget = Join-Path $confinedRoot '_Node_0\Fabric\Fabric.11.3.365.1'
                $appTarget = Join-Path $confinedRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.1.0'
                [void][IO.Directory]::CreateDirectory($confinedTarget)
                [void][IO.Directory]::CreateDirectory($appTarget)
                $nodeCodeLink = Join-Path $confinedRoot '_Node_0\Fabric\Fabric.Code'
                $appCodeLink = Join-Path $confinedRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current'
                cmd.exe /c mklink /J "$nodeCodeLink" "$confinedTarget" | Out-Null
                cmd.exe /c mklink /J "$appCodeLink" "$appTarget" | Out-Null
                $confinedEligible = [bool](Test-FabricLiftNativeGenerationTree $confinedRoot $topo -Data)

                $externalRoot = Join-Path $protectedBase 'external-gen'
                [void][IO.Directory]::CreateDirectory((Join-Path $externalRoot '_Node_0\Fabric'))
                $extLink = Join-Path $externalRoot '_Node_0\Fabric\Fabric.Code'
                cmd.exe /c mklink /J "$extLink" "$externalBase" | Out-Null
                $externalEligible = [bool](Test-FabricLiftNativeGenerationTree $externalRoot $topo -Data)

                $chainedRoot = Join-Path $protectedBase 'chained-gen'
                [void][IO.Directory]::CreateDirectory((Join-Path $chainedRoot '_Node_0\Fabric'))
                $hopLink = Join-Path $chainedRoot '_Node_0\Fabric\HopTarget'
                $firstLink = Join-Path $chainedRoot '_Node_0\Fabric\Fabric.Code'
                cmd.exe /c mklink /J "$hopLink" "$externalBase" | Out-Null
                cmd.exe /c mklink /J "$firstLink" "$hopLink" | Out-Null
                $chainedEligible = [bool](Test-FabricLiftNativeGenerationTree $chainedRoot $topo -Data)

                [IO.Directory]::Delete($firstLink)
                [IO.Directory]::Delete($hopLink)
                [IO.Directory]::Delete($extLink)
                [IO.Directory]::Delete($appCodeLink)
                [IO.Directory]::Delete($nodeCodeLink)

                [Console]::Out.Write((ConvertTo-Json @{
                    confinedEligible = $confinedEligible
                    externalEligible = $externalEligible
                    chainedEligible = $chainedEligible
                } -Compress))
            } finally {
                Remove-Item -LiteralPath $protectedBase -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $externalBase -Recurse -Force -ErrorAction SilentlyContinue
            }
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsTrue(doc.RootElement.GetProperty("confinedEligible").GetBoolean());
        Assert.IsFalse(doc.RootElement.GetProperty("externalEligible").GetBoolean());
        Assert.IsFalse(doc.RootElement.GetProperty("chainedEligible").GetBoolean());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NodeLinksRejectExternalUncAndVolumeTargetsEvenWhenDecoySubdirectoryExists()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string script = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')

            $protectedBase = Join-Path $env:TEMP ("fl-unc-link-" + [guid]::NewGuid().ToString('N'))
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
            [void][IO.Directory]::CreateDirectory($protectedBase, $acl)

            try {
                $topo = New-FabricLiftExpectedTopology @([pscustomobject]@{ name = 'Worker'; count = 1 })
                $root = Join-Path $protectedBase 'gen-unc'
                $decoyUnc = Join-Path $root '_Node_0\UNC\127.0.0.1\c$\OutsideShare'
                [void][IO.Directory]::CreateDirectory($decoyUnc)

                $uncSymlink = Join-Path $root '_Node_0\Fabric.Code'
                cmd.exe /c mklink /D "$uncSymlink" "\\127.0.0.1\c$\OutsideShare" | Out-Null
                $uncApproved = [bool](Test-FabricLiftNativeGenerationTree $root $topo -Data)
                [IO.Directory]::Delete($uncSymlink)

                [Console]::Out.Write((ConvertTo-Json @{
                    uncApproved = $uncApproved
                } -Compress))
            } finally {
                Remove-Item -LiteralPath $protectedBase -Recurse -Force -ErrorAction SilentlyContinue
            }
            """;

        var result = harness.RunIsolatedScript(script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(
            doc.RootElement.GetProperty("uncApproved").GetBoolean(),
            "Get-FabricLiftNativeGenerationLinkTarget treated Windows PowerShell SymbolicLink Target 'UNC\\127.0.0.1\\c$\\OutsideShare' as a relative path under _Node_0 and approved an external UNC symlink."
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void RetirementRejectsSameCountForeignAppsOrphanTypesAndLateHealthErrorsBeforeBoundedStop()
    {
        var result = RunRealityLifecycle(
            """
            $old = Invoke-FabricLiftRequest $request
            $name = 'fabric:/OwnedGuest'
            $package = Join-Path $PWD 'owned-guest-pkg'
            $appManifest = '<ApplicationManifest ApplicationTypeName="OwnedType" ApplicationTypeVersion="1.0" />'
            Write-FabricLiftUtf8File (Join-Path $package 'ApplicationManifest.xml') $appManifest -CreateNew
            $typeStore = Join-Path $script:runtime.FabricDataRoot 'ImageStoreShare\Store\OwnedType'
            $regPath = Join-Path $typeStore 'ApplicationManifest.1.0.xml'
            $script:liveApps = @()
            $script:liveTypes = @()

            function Test-ServiceFabricApplicationPackage { param($ApplicationPackagePath, $ApplicationParameter) $true }
            function Get-FabricLiftProvisionedManifestHash { param($Manifest, $TypeName, $CodePath) Get-FabricLiftXmlHash $Manifest }
            function Get-ServiceFabricApplication {
                param($ApplicationName, $TimeoutSec, $ErrorAction)
                if ($ApplicationName) {
                    @($script:liveApps | Where-Object { [string]$_.ApplicationName -ceq [string]$ApplicationName })
                } else {
                    $script:liveApps
                }
            }
            function Get-ServiceFabricApplicationType {
                param($ApplicationTypeName, $ApplicationTypeVersion, [switch]$UsePaging, $TimeoutSec, $ErrorAction)
                if (-not $ApplicationTypeName -and -not $UsePaging) { throw 'Unpaged retirement query' }
                $script:liveTypes
            }
            function Copy-ServiceFabricApplicationPackage {
                param($ApplicationPackagePath, $ImageStoreConnectionString, $ApplicationPackagePathInImageStore, $TimeoutSec, $ErrorAction)
                Copy-Item -LiteralPath $ApplicationPackagePath -Destination (Join-Path $ImageStoreConnectionString.Substring(5) $ApplicationPackagePathInImageStore) -Recurse
            }
            function Register-ServiceFabricApplicationType {
                param($ApplicationPathInImageStore, $ApplicationPackageCleanupPolicy, $TimeoutSec, $ErrorAction)
                Write-FabricLiftUtf8File $regPath $appManifest -CreateNew
                $script:liveTypes = @([pscustomobject]@{ ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'; Status = 'Available' })
            }
            function Get-ServiceFabricApplicationManifest {
                param($ApplicationTypeName, $ApplicationTypeVersion, $TimeoutSec, $ErrorAction)
                [IO.File]::ReadAllText($regPath)
            }
            function New-ServiceFabricApplication {
                param($ApplicationName, $ApplicationTypeName, $ApplicationTypeVersion, $ApplicationParameter, $TimeoutSec, $ErrorAction)
                Write-FabricLiftUtf8File (Join-Path $typeStore 'apps\OwnedType_App1\ApplicationInstance.1.xml') `
                    '<ApplicationInstance NameUri="fabric:/OwnedGuest" ApplicationTypeName="OwnedType" ApplicationTypeVersion="1.0" ApplicationId="OwnedType_App1" Version="1" />' -CreateNew
                $script:liveApps = @([pscustomobject]@{
                    ApplicationName = $name; ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'
                    ApplicationStatus = 'Ready'; ApplicationParameters = @{}
                })
            }

            $null = Invoke-FabricLiftRequest ([pscustomobject]@{
                operation = 'deploy'; endpoint = $request.endpoint; nodeTypes = $request.nodeTypes
                workRoot = $request.workRoot; dataRoot = $request.dataRoot; logRoot = $request.logRoot
                manifestSha256 = $old.manifestSha256; generationId = $old.generationId
                applicationName = $name; packagePath = $package
            })

            $request.overwrite = 'force'

            $script:liveApps = @([pscustomobject]@{
                ApplicationName = 'fabric:/UnexpectedApp'; ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'
                ApplicationStatus = 'Ready'; ApplicationParameters = @{}
            })
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'

            $script:liveApps = @([pscustomobject]@{
                ApplicationName = $name; ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'
                ApplicationStatus = 'Upgrading'; ApplicationParameters = @{}
            })
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'

            $script:liveApps = @([pscustomobject]@{
                ApplicationName = $name; ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'
                ApplicationStatus = 'Ready'; ApplicationParameters = @{}
            })
            $script:liveTypes = @([pscustomobject]@{ ApplicationTypeName = 'UnexpectedType'; ApplicationTypeVersion = '1.0'; Status = 'Available' })
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'

            $script:liveTypes = @([pscustomobject]@{ ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'; Status = 'Provisioning' })
            Assert-Rejected 'Native application inventory does not match protected deployment receipts.'
            Assert-Calls 'configure,start'
            $script:liveTypes = @([pscustomobject]@{ ApplicationTypeName = 'OwnedType'; ApplicationTypeVersion = '1.0'; Status = 'Available' })

            foreach ($lateFailure in @('clusterError', 'nodeError', 'nodeDown', 'uosError')) {
                $script:degradeOnBundle = $lateFailure
                Assert-Rejected 'Owned fresh cluster is not healthy; recovery is not supported.'
                Assert-Calls 'configure,start'
                if ((Get-FabricLiftDedicatedState).phase -cne 'completed') {
                    throw "Health error '$lateFailure' altered dedicated phase before bounded stop."
                }
                $script:clusterHealth = 'Ok'
                $script:nodeHealth = 'Ok'
                $script:nodeStatus = 'Up'
                $script:uosHealth = 'Ok'
                $script:degradeOnBundle = ''
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DedicatedHostRejectsNullGenerationIdOnDeployAndOwnedObserveWithoutBypassingReceipts()
    {
        var result = RunRealityLifecycle(
            """
            $active = Invoke-FabricLiftRequest $request
            $appName = 'fabric:/Guest'
            $pkg = Join-Path $PWD 'null-gen-pkg'
            $manifestText = '<ApplicationManifest ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0" />'
            Write-FabricLiftUtf8File (Join-Path $pkg 'ApplicationManifest.xml') $manifestText -CreateNew

            $storeRoot = Join-Path $script:runtime.FabricDataRoot 'ImageStoreShare'
            $instancePath = Join-Path $storeRoot 'Store\GuestType\apps\GuestType_App1\ApplicationInstance.1.xml'
            Write-FabricLiftUtf8File $instancePath '<ApplicationInstance NameUri="fabric:/Guest" ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0" ApplicationId="GuestType_App1" Version="1" />' -CreateNew

            $manifestXml = Read-FabricLiftXmlFile (Join-Path $pkg 'ApplicationManifest.xml')
            $fakeId = 'b' * 32
            $unscopedMarker = [pscustomobject][ordered]@{
                schemaVersion = 3
                manifestSha256 = $active.manifestSha256
                packageSha256 = Get-FabricLiftDirectoryHash $pkg
                treeSha256 = Get-FabricLiftDirectoryHash $pkg
                applicationName = $appName
                applicationType = 'GuestType'
                applicationTypeVersion = '1.0.0'
                applicationManifestSha256 = Get-FabricLiftXmlHash $manifestXml
                nativeApplicationId = 'GuestType_App1'
                parametersSha256 = Get-FabricLiftParameterHash @{}
                imagePath = "FabricLift/$fakeId"
                completed = $true
            }
            $unscopedPath = Get-FabricLiftDeploymentMarkerPath $request.workRoot $appName $null
            Write-FabricLiftUtf8File $unscopedPath (ConvertTo-FabricLiftJson $unscopedMarker) -CreateNew

            function Get-ServiceFabricApplication {
                param($ApplicationName, $TimeoutSec, $ErrorAction)
                [pscustomobject]@{
                    ApplicationName = $appName; ApplicationTypeName = 'GuestType'; ApplicationTypeVersion = '1.0.0'
                    ApplicationStatus = 'Ready'; ApplicationParameters = @{}
                }
            }
            function Get-ServiceFabricApplicationManifest {
                param($ApplicationTypeName, $ApplicationTypeVersion, $TimeoutSec, $ErrorAction)
                $manifestText
            }
            function Get-ServiceFabricApplicationHealth { param($ApplicationName, $TimeoutSec) 'Ok' }

            $nullGenObserveRejected = $false
            $observedDeploymentId = ''
            try {
                $obs = Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'observe'
                    endpoint = '127.0.0.1:19000'
                    workRoot = $request.workRoot
                    dataRoot = $script:runtime.FabricDataRoot
                    logRoot = $script:runtime.FabricLogRoot
                    manifestSha256 = $active.manifestSha256
                    generationId = $null
                    ownedDeployments = [pscustomobject]@{ 'fabric:/Guest' = $fakeId }
                })
                $observedDeploymentId = [string]$obs.applications[0].deploymentId
            } catch [InvalidOperationException] {
                $nullGenObserveRejected = $true
            }

            Remove-Item -LiteralPath $unscopedPath -Force
            Remove-Item -LiteralPath (Join-Path $storeRoot 'Store') -Recurse -Force
            $script:unreceiptedDeployed = $false
            function Test-ServiceFabricApplicationPackage { param($ApplicationPackagePath, $ApplicationParameter) $true }
            function Get-FabricLiftProvisionedManifestHash { param($Manifest, $TypeName, $CodePath) Get-FabricLiftXmlHash $Manifest }
            function Get-ServiceFabricApplication { param($ApplicationName, $TimeoutSec, $ErrorAction) @() }
            function Get-ServiceFabricApplicationType { param($ApplicationTypeName, $ApplicationTypeVersion, $TimeoutSec, $ErrorAction) @() }
            function Copy-ServiceFabricApplicationPackage {
                param($ApplicationPackagePath, $ImageStoreConnectionString, $ApplicationPackagePathInImageStore, $TimeoutSec, $ErrorAction)
                Copy-Item -LiteralPath $ApplicationPackagePath -Destination (Join-Path $ImageStoreConnectionString.Substring(5) $ApplicationPackagePathInImageStore) -Recurse
            }
            function Register-ServiceFabricApplicationType { param($ApplicationPathInImageStore, $ApplicationPackageCleanupPolicy, $TimeoutSec, $ErrorAction) }
            function New-ServiceFabricApplication {
                param($ApplicationName, $ApplicationTypeName, $ApplicationTypeVersion, $ApplicationParameter, $TimeoutSec, $ErrorAction)
                $script:unreceiptedDeployed = $true
                Write-FabricLiftUtf8File $instancePath '<ApplicationInstance NameUri="fabric:/Guest" ApplicationTypeName="GuestType" ApplicationTypeVersion="1.0.0" ApplicationId="GuestType_App1" Version="1" />' -CreateNew
            }

            $nullGenDeployRejected = $false
            try {
                [void](Invoke-FabricLiftRequest ([pscustomobject]@{
                    operation = 'deploy'
                    endpoint = '127.0.0.1:19000'
                    nodeTypes = $request.nodeTypes
                    manifestSha256 = $active.manifestSha256
                    generationId = $null
                    applicationName = $appName
                    packagePath = $pkg
                }))
            } catch [InvalidOperationException] {
                $nullGenDeployRejected = $true
            }

            if (-not $nullGenObserveRejected -and $observedDeploymentId -ceq $fakeId) {
                throw 'Dedicated host trusted an unscoped deployment marker when generationId was null.'
            }
            if (-not $nullGenDeployRejected -or $script:unreceiptedDeployed) {
                throw 'Dedicated host allowed unreceipted deployment when generationId was null.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PostRemovalResidualTargetInformationWithForeignCurrentManifestIsRejected()
    {
        var result = RunRealityLifecycle(
            """
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'

            $foreignManifest = Join-Path $request.dataRoot 'foreign-manifest.xml'
            Write-FabricLiftUtf8File $foreignManifest '<ClusterManifest Name="Foreign" />' -CreateNew
            $escapedForeign = [Security.SecurityElement]::Escape($foreignManifest)
            $script:targetInfoOnRemove = "<TargetInformation><CurrentInstallation ClusterManifestLocation='$escapedForeign' /></TargetInformation>"

            Assert-Rejected 'Native node configuration points outside the dedicated generation.'
            Assert-Calls 'configure,start,stop,remove'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PostRemovalNativeAbsenceDoesNotOverrideSurvivingBootstrapManifest()
    {
        var result = RunRealityLifecycle(
            """
            function Remove-ServiceFabricNodeConfiguration {
                param([switch]$Force, [switch]$Confirm, $ErrorAction)
                $script:calls += 'remove'
                $script:configured = $false
            }
            $null = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Native removal left the dedicated bootstrap manifest.'
            Assert-Calls 'configure,start,stop,remove'
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PostRemovalEmptyRegistryRootStringsRefuseReplacementAndPreserveResidualSurvivors()
    {
        var result = RunRealityLifecycle(
            """
            $script:clearRootsToEmptyStringOnRemove = $true
            $script:leaveFabricHostSettingsOnRemove = $true

            $gen1 = Invoke-FabricLiftRequest $request
            $request.overwrite = 'force'
            Assert-Rejected 'Registered Service Fabric roots do not match the dedicated generation.'

            Assert-Calls 'configure,start,stop,remove'
            if (-not (Test-Path -LiteralPath (Join-Path $request.dataRoot "$($gen1.generationId)\FabricHostSettings.xml")) -or
                -not (Test-Path -LiteralPath (Join-Path $request.logRoot "$($gen1.generationId)\native.log"))) {
                throw 'Expected residual FabricHostSettings.xml and native.log survivors to remain untouched.'
            }
            if ((Get-FabricLiftDedicatedState).phase -cne 'retiring-remove') {
                throw 'An unknown registration outcome must not authorize a new generation.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PortProofFailsClosedBeforeBoundedStopOnLiveLoopbackListenerTimeWaitAndProbeErrors()
    {
        using var listener = BindLoopbackApplicationListener(out var occupiedAppPort);
        try
        {
            var result = RunRealityLifecycle(
                $$"""
                $old = Invoke-FabricLiftRequest $request
                $request.overwrite = 'force'

                $script:realLoopbackProbePort = {{occupiedAppPort}}
                Assert-Rejected 'Fresh allocation conflicts with host-bound port {{occupiedAppPort}}.'
                Assert-Calls 'configure,start'
                $script:realLoopbackProbePort = 0

                $script:socketMode = 'timeWaitZeroOwner'
                Assert-Rejected 'Fresh allocation conflicts with host-bound port 19000.'
                Assert-Calls 'configure,start'

                $script:socketMode = 'gatewayOnClusterPort'
                Assert-Rejected 'Fresh allocation conflicts with host-bound port 19002.'
                Assert-Calls 'configure,start'

                $script:socketMode = 'cimQueryThrows'
                Assert-Rejected 'Fresh allocation conflicts with host-bound port 19000.'
                Assert-Calls 'configure,start'

                $script:socketMode = ''
                $script:portRangeThrows = $true
                Assert-Rejected 'Could not inspect excluded host port ranges.'
                Assert-Calls 'configure,start'
                if ((Get-FabricLiftDedicatedState).phase -cne 'completed') {
                    throw 'Failed port proof altered completed state.'
                }
                """
            );

            Assert.AreEqual(0, result.ExitCode, result.Stderr);
            Assert.AreEqual("REALITY_OK", result.Stdout);
        }
        finally
        {
            listener.Stop();
        }
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PortProofAttributesRealDualStackHttpSysEventStoreExclusionAcrossIpv4AndIpv6()
    {
        var result = RunRealityLifecycle(
            """
            $codeEs = Join-Path $nativeCode '__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
            Write-FabricLiftUtf8File $codeEs 'REAL_ES_BINARY_BYTES' -CreateNew
            $script:createAppNodeEventStore = $true
            $script:socketMode = 'realDualStackEventStoreOnly'
            $old = Invoke-FabricLiftRequest $request

            $script:dualStackBothFamilyExclusions = $true
            $request.overwrite = 'force'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($new.generationId -ceq $old.generationId) {
                throw 'Expected new generation after real dual-stack EventStore attribution.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PortProofAttributesSameSecondReciprocalPinnedLeaseConnections()
    {
        var result = RunRealityLifecycle(
            """
            $request.nodeTypes = @([pscustomobject]@{ name = 'OldPrimary'; count = 2 })
            $script:socketMode = 'sameSecondReciprocalLeaseOnly'
            $old = Invoke-FabricLiftRequest $request

            $request.overwrite = 'force'
            $new = Invoke-FabricLiftRequest $request
            Assert-Calls 'configure,start,stop,remove,configure,start'
            if ($new.generationId -ceq $old.generationId) {
                throw 'Expected new generation after same-second reciprocal lease attribution.'
            }
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REALITY_OK", result.Stdout);
    }

    private static TcpListener BindLoopbackApplicationListener(out int boundPort)
    {
        for (var port = 30500; port <= 30999; port++)
        {
            var candidate = new TcpListener(IPAddress.Loopback, port);
            try
            {
                candidate.Start();
                boundPort = port;
                return candidate;
            }
            catch (SocketException)
            {
                candidate.Stop();
            }
        }

        throw new InvalidOperationException("No free loopback port in 30500..30999 for test.");
    }

    private static FabricLiftScriptResult RunRealityLifecycle(string scenario)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("reality");
        Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        var json = JsonSerializer.Serialize(
            new
            {
                operation = "fresh",
                endpoint = "127.0.0.1:19000",
                workRoot = work,
                dataRoot = data,
                logRoot = log,
                overwrite = (string?)null,
                nodeTypes = new[] { new { name = "OldPrimary", count = 1 } },
            }
        );
        var script = $$"""
            {{RealityFixture}}
            $request = ConvertFrom-Json -InputObject '{{json.Replace(
                "'",
                "''",
                StringComparison.Ordinal
            )}}'
            {{scenario}}
            [Console]::Out.Write('REALITY_OK')
            """;

        return harness.RunIsolatedScript(script, mockDedicatedHost: true);
    }

    private const string RealityFixture = """
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version 2.0
        Import-Module NetTCPIP -ErrorAction Stop
        . (Join-Path $PWD 'FabricLift.Common.ps1')
        . (Join-Path $PWD 'FabricLift.Bundle.ps1')
        . (Join-Path $PWD 'FabricLift.Operations.ps1')

        $script:state = $null
        $script:calls = @()
        $script:runtime = [pscustomobject]@{}
        $script:configured = $false
        $script:status = 'Stopped'
        $script:lockHeld = $false
        $script:topology = $null
        $script:clusterHealth = 'Ok'
        $script:nodeHealth = 'Ok'
        $script:nodeStatus = 'Up'
        $script:uosHealth = 'Ok'
        $script:degradeOnBundle = ''
        $script:dedicatedParent = ''
        $script:targetInfoOnRemove = ''
        $script:clearRootsToEmptyStringOnRemove = $false
        $script:leaveFabricHostSettingsOnRemove = $false
        $script:realLoopbackProbePort = 0
        $script:socketMode = ''
        $script:portRangeThrows = $false
        $script:createAppNodeEventStore = $false
        $script:dualStackBothFamilyExclusions = $false
        $secondFloor = [DateTime]::new(2026, 12, 5, 16, 0, 10, [DateTimeKind]::Utc)
        $nativeCode = Join-Path $PWD 'Fabric\Fabric.Code'
        [void][IO.Directory]::CreateDirectory($nativeCode)

        function Initialize-NativeAclFixture {
            $script:dedicatedParent = [IO.Path]::GetDirectoryName($request.workRoot)
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
            [IO.Directory]::SetAccessControl($script:dedicatedParent, $acl)
        }
        $script:readNativeAcl = ${function:Get-FabricLiftDedicatedSecurityDescriptor}
        function Get-FabricLiftDedicatedSecurityDescriptor {
            param([string]$Path)
            if ($script:dedicatedParent) {
                if ($Path -ceq [IO.Path]::GetPathRoot($Path)) {
                    return [Security.AccessControl.RawSecurityDescriptor]::new(
                        'O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:PAI(A;;0x4;;;AU)(A;OICIIO;0xe0010000;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
                    )
                }
                if (Test-FabricLiftPathContains $script:dedicatedParent $Path) {
                    return & $script:readNativeAcl $Path
                }
            }
            return [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)')
        }

        function Assert-FabricLiftAdministrator { }
        function Open-FabricLiftHostMutex {
            if ($script:lockHeld) { throw 'Mutex is already held' }
            $script:lockHeld = $true
            'mutex'
        }
        function Close-FabricLiftHostMutex {
            param($Mutex)
            if ($Mutex -cne 'mutex' -or -not $script:lockHeld) { throw 'Mutex released illegally' }
            $script:lockHeld = $false
        }
        function Get-FabricLiftDedicatedState {
            if ($script:state) { ConvertFrom-Json -InputObject $script:state }
        }
        function Set-FabricLiftDedicatedState {
            param($Record)
            if (-not $script:lockHeld) { throw 'State write without mutex' }
            $script:state = ConvertTo-FabricLiftJson $Record
        }
        function Get-ItemProperty { param($LiteralPath, $ErrorAction) $script:runtime }
        function Import-FabricLiftServiceFabricModule { }
        function Get-ServiceFabricNodeConfiguration {
            param($TimeoutSec, $ErrorAction)
            if ($script:configured) {
                [IO.File]::ReadAllText((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
            }
        }
        function Get-Service {
            param($Name, $ErrorAction)
            $svc = [pscustomobject]@{ Status = $script:status; DependentServices = @() }
            $svc | Add-Member -MemberType ScriptMethod -Name Dispose -Value { }
            $svc | Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {
                param($Expected, $Duration)
                if ($script:status -ne $Expected -or $Duration.TotalSeconds -le 0 -or $Duration.TotalSeconds -gt 120) {
                    throw 'Expected bounded service wait'
                }
            }
            $svc
        }
        function Request-FabricLiftHostStop {
            param($Service)
            if ($Service.Status -cne 'Running' -or -not $script:lockHeld -or
                (Get-FabricLiftDedicatedState).phase -cne 'retiring-stop') {
                throw 'Unexpected service stop'
            }
            $script:calls += 'stop'
            $script:status = 'Stopped'
        }
        function Get-Process { param($Name, $Id, $ErrorAction) }
        function Get-CimInstance {
            param($ClassName, $Filter, $OperationTimeoutSec, $ErrorAction)
            if ($script:socketMode -ceq 'cimQueryThrows') { throw 'Simulated CIM failure' }
            if ($ClassName -ceq 'Win32_Service' -and $Filter -ceq "Name = 'FabricHostSvc'") {
                [pscustomobject]@{ ProcessId = [uint32]100; State = 'Running' }
            } elseif ($ClassName -ceq 'Win32_Process') {
                switch ($Filter) {
                    'ProcessId = 100' {
                        [pscustomobject]@{
                            ProcessId = [uint32]100; ParentProcessId = [uint32]20
                            ExecutablePath = Join-Path $PWD 'FabricHost.exe'
                            CreationDate = $secondFloor.AddSeconds(-5)
                        }
                    }
                    'ProcessId = 101' {
                        [pscustomobject]@{
                            ProcessId = [uint32]101; ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $nativeCode 'Fabric.exe'
                            CreationDate = $secondFloor.AddMilliseconds(250)
                        }
                    }
                    'ProcessId = 102' {
                        [pscustomobject]@{
                            ProcessId = [uint32]102; ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $nativeCode 'FabricGateway.exe'
                            CreationDate = $secondFloor.AddMilliseconds(540)
                        }
                    }
                    'ProcessId = 103' {
                        [pscustomobject]@{
                            ProcessId = [uint32]103; ParentProcessId = [uint32]100
                            ExecutablePath = Join-Path $script:runtime.FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                            CreationDate = $secondFloor.AddMilliseconds(700)
                        }
                    }
                    default {
                        Microsoft.PowerShell.Management\Get-CimInstance -ClassName $ClassName -Filter $Filter -OperationTimeoutSec 5 -ErrorAction SilentlyContinue
                    }
                }
            } else {
                throw 'Unexpected CIM class'
            }
        }
        function Get-FabricLiftHttpRegistrations {
            if ($script:status -ceq 'Running' -and $script:socketMode -ceq 'realDualStackEventStoreOnly') {
                [pscustomobject]@{
                    Scheme = 'http'; Host = '+'; Port = 30001; Path = '/'; Owners = @(103); Active = $true
                }
            }
        }
        function Test-FabricLiftClientListener { param($Endpoint) $script:status -ceq 'Running' }
        function Get-NetTCPConnection {
            param($ErrorAction)
            if ($script:realLoopbackProbePort -gt 0) {
                NetTCPIP\Get-NetTCPConnection -LocalPort $script:realLoopbackProbePort -ErrorAction Stop
                return
            }
            if ($script:status -cne 'Running') { return }
            if ($script:socketMode -ceq 'timeWaitZeroOwner') {
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19000; OwningProcess = [uint32]0; State = 'TimeWait' }
            } elseif ($script:socketMode -ceq 'gatewayOnClusterPort') {
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19002; OwningProcess = [uint32]102; State = 'Listen'; CreationTime = $secondFloor }
            } elseif ($script:socketMode -ceq 'cimQueryThrows') {
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19000; OwningProcess = [uint32]102; State = 'Listen'; CreationTime = $secondFloor }
            } elseif ($script:socketMode -ceq 'realDualStackEventStoreOnly') {
                [pscustomobject]@{ LocalAddress = '::'; LocalPort = [uint16]30001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
            } elseif ($script:socketMode -ceq 'sameSecondReciprocalLeaseOnly') {
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]19001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.2'; LocalPort = [uint16]19001; OwningProcess = [uint32]4; State = 'Listen'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.2'; LocalPort = [uint16]19001; RemoteAddress = '127.0.0.1'; RemotePort = [uint16]49160; OwningProcess = [uint32]4; State = 'Established'; CreationTime = $secondFloor }
                [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = [uint16]49160; RemoteAddress = '127.0.0.2'; RemotePort = [uint16]19001; OwningProcess = [uint32]4; State = 'Established'; CreationTime = $secondFloor }
            }
        }
        function Get-NetUDPEndpoint { param($ErrorAction) }
        function Get-FabricLiftHostPortRanges {
            if ($script:portRangeThrows) {
                throw (New-FabricLiftSafeException 'Could not inspect excluded host port ranges.')
            }
            if ($script:status -ceq 'Running' -and $script:dualStackBothFamilyExclusions) {
                [pscustomobject]@{ Start = 30001; End = 30001; Kind = 'excluded'; Protocol = 'tcp'; Family = 'ipv4'; Administered = $false }
                [pscustomobject]@{ Start = 30001; End = 30001; Kind = 'excluded'; Protocol = 'tcp'; Family = 'ipv6'; Administered = $false }
            }
        }
        function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $nativeCode } }
        function New-FabricLiftConfigObject {
            param($Install, $NodeTypes, $DataRoot, $LogRoot)
            [pscustomobject]@{ topology = Get-FabricLiftTopologyHash $NodeTypes $DataRoot $LogRoot }
        }
        function New-FabricLiftBundle {
            param($Request, $NodeTypes, $WorkRoot, $DataRoot, $LogRoot, $Generation, $ConfigJson)
            if ($script:degradeOnBundle -ceq 'clusterError') { $script:clusterHealth = 'Error' }
            elseif ($script:degradeOnBundle -ceq 'nodeError') { $script:nodeHealth = 'Error' }
            elseif ($script:degradeOnBundle -ceq 'nodeDown') { $script:nodeStatus = 'Down' }
            elseif ($script:degradeOnBundle -ceq 'uosError') { $script:uosHealth = 'Error' }
            $path = Join-Path (Get-FabricLiftGenerationPath $WorkRoot $Generation) 'Bundle'
            $manifest = "<ClusterManifest Name='$Generation' />"
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterManifest.xml') $manifest -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterConfig.json') $ConfigJson -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'ClusterConfigMetadata.json') '{}' -CreateNew
            Write-FabricLiftUtf8File (Join-Path $path 'OperatorPin.json') '{}' -CreateNew
            [pscustomobject]@{ BundlePath = $path; Pin = [pscustomobject]@{
                manifestSha256 = Get-FabricLiftTextHash $manifest
                configSha256 = Get-FabricLiftTextHash $ConfigJson
                metadataSha256 = Get-FabricLiftTextHash '{}'
            } }
        }
        function New-ServiceFabricNodeConfiguration {
            param($ClusterManifestPath, $FabricDataRoot, $FabricLogRoot, [switch]$RunFabricHostServiceAsManual, $ErrorAction)
            $script:calls += 'configure'
            $script:configured = $true
            $script:runtime = [pscustomobject]@{ FabricDataRoot = $FabricDataRoot; FabricLogRoot = $FabricLogRoot }
            [void][IO.Directory]::CreateDirectory($FabricDataRoot)
            [void][IO.Directory]::CreateDirectory($FabricLogRoot)
            Write-FabricLiftUtf8File (Join-Path $FabricLogRoot 'native.log') 'native' -CreateNew
            [IO.File]::Copy($ClusterManifestPath, (Join-Path $FabricDataRoot 'clusterManifest.xml'))
            if ($script:dedicatedParent) {
                $acl = [Security.AccessControl.DirectorySecurity]::new()
                $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;0x1301bf;;;LS)(A;OICI;0x1301bf;;;NS)(A;OICI;FA;;;BA)')
                [IO.Directory]::SetAccessControl($FabricDataRoot, $acl)
                [IO.Directory]::SetAccessControl($FabricLogRoot, $acl)
            }
            if ($script:createAppNodeEventStore) {
                $appEs = Join-Path $FabricDataRoot '_App\_Node_0\__FabricSystem_App4294967295\ES.Code.Current\EventStore.Service.exe'
                Write-FabricLiftUtf8File $appEs 'REAL_ES_BINARY_BYTES' -CreateNew
            }
            $script:topology = New-FabricLiftExpectedTopology $request.nodeTypes
        }
        function Start-Service {
            param($Name, $ErrorAction)
            $script:calls += 'start'
            $script:status = 'Running'
            if ($script:dedicatedParent) {
                foreach ($sub in '_App', 'IB') {
                    $dir = Join-Path $script:runtime.FabricDataRoot $sub
                    [void][IO.Directory]::CreateDirectory($dir)
                    & "$env:SystemRoot\System32\icacls.exe" $dir /setowner '*S-1-5-20' | Out-Null
                    if ($LASTEXITCODE -ne 0) { throw 'Could not apply the native NETWORK SERVICE test owner.' }
                }
            }
        }
        function Remove-ServiceFabricNodeConfiguration {
            param([switch]$Force, [switch]$Confirm, [switch]$DeleteLog, $ErrorAction)
            if (-not $Force -or $Confirm -or $DeleteLog -or $script:status -cne 'Stopped') { throw 'Unexpected removal' }
            $script:calls += 'remove'
            if ($script:targetInfoOnRemove) {
                Write-FabricLiftUtf8File (Join-Path $script:runtime.FabricDataRoot 'TargetInformation.xml') $script:targetInfoOnRemove -CreateNew
            }
            if ($script:leaveFabricHostSettingsOnRemove) {
                Write-FabricLiftUtf8File (Join-Path $script:runtime.FabricDataRoot 'FabricHostSettings.xml') '<Settings />' -CreateNew
            }
            [IO.File]::Delete((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
            if ($script:clearRootsToEmptyStringOnRemove) {
                $script:runtime = [pscustomobject]@{ FabricDataRoot = ''; FabricLogRoot = '' }
            }
            $script:configured = $false
        }
        function Assert-FabricLiftActiveManifest {
            param($Endpoint, $ExpectedManifestSha256, $NodeTypes, $DataRoot, $LogRoot, $WorkRoot, $Deadline,
                [switch]$SkipConnect, [switch]$SkipSdkValidation, [switch]$AllowMissingBootstrap, [scriptblock]$ImageStoreAction)
            $effectiveData = if ($DataRoot) { $DataRoot } else { $script:runtime.FabricDataRoot }
            $path = Join-Path $effectiveData 'clusterManifest.xml'
            $null = Read-FabricLiftXmlFile $path $ExpectedManifestSha256
            if ($ImageStoreAction) { & $ImageStoreAction (Join-Path $effectiveData 'ImageStoreShare') }
            $path
        }
        function Connect-ServiceFabricCluster { param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec, $ErrorAction) }
        function Get-ServiceFabricClusterManifest {
            param($TimeoutSec, $ErrorAction)
            [IO.File]::ReadAllText((Join-Path $script:runtime.FabricDataRoot 'clusterManifest.xml'))
        }
        function Get-ServiceFabricClusterHealth { param($TimeoutSec) $script:clusterHealth }
        function Get-ServiceFabricNode {
            param($TimeoutSec)
            foreach ($node in $script:topology.Nodes) {
                [pscustomobject]@{ NodeName = $node.name; NodeType = $node.type; IpAddressOrFQDN = $node.ip; NodeStatus = $script:nodeStatus }
            }
        }
        function Get-ServiceFabricNodeHealth { param($NodeName, $TimeoutSec) $script:nodeHealth }
        function Get-ServiceFabricServiceHealth { param($ServiceName, $TimeoutSec) $script:uosHealth }
        function Get-ServiceFabricApplication { param($ApplicationName, $TimeoutSec, $ErrorAction) }
        function Get-ServiceFabricApplicationType {
            param([switch]$UsePaging, $TimeoutSec, $ErrorAction)
            if (-not $UsePaging) { throw 'Retirement must query all registrations' }
        }
        function Get-FabricLiftPinnedImageStore { param($Manifest, $RuntimeData) Join-Path $RuntimeData 'ImageStoreShare' }
        function Get-ServiceFabricDeployedReplica {
            param($NodeName, $ApplicationName, $TimeoutSec, $ErrorAction)
            if ($NodeName -ceq '_Node_0' -and $ApplicationName -ceq 'fabric:/System' -and $script:createAppNodeEventStore) {
                [pscustomobject]@{
                    ServiceName = [uri]'fabric:/System/EventStoreService'; ServiceTypeName = 'EventStoreServiceType'
                    ServiceManifestName = 'ES'; CodePackageName = 'Code'; HostProcessId = [int64]103
                    ReplicaStatus = 'Ready'; Address = '{"Endpoints":{"RestEndpoint":"http://127.0.0.1:30001/"}}'
                }
            }
        }
        function Wait-FabricLiftObservationReady {
            param($Endpoint, $OnlyApplicationName, $ExpectedManifestSha256, $TimeoutSeconds, $Deadline,
                $WorkRoot, $OwnedDeployments, $ConsecutiveReady, [switch]$RequireApplication, [switch]$ClusterOnly, $Generation)
            Get-FabricLiftObservation $Endpoint $OnlyApplicationName $ExpectedManifestSha256 `
                -WorkRoot $WorkRoot -OwnedDeployments $OwnedDeployments -ClusterOnly:$ClusterOnly -Generation $Generation
        }
        function Assert-Rejected([string]$Message) {
            try { $null = Invoke-FabricLiftRequest $request } catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq $Message) { return }
                throw
            }
            throw "Expected lifecycle rejection: $Message"
        }
        function Assert-Calls([string]$Expected) {
            if (($script:calls -join ',') -cne $Expected -or $script:lockHeld) {
                throw "Wrong native lifecycle sequence: $($script:calls -join ',')"
            }
        }
        """;
}
