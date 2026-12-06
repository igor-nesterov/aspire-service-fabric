using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
[TestCategory("Portable")]
public sealed class FabricLiftDedicatedProofTests
{
    [TestMethod]
    public void NativeSealAllowsItsOwnReadWatcherButRefusesAnotherProcess()
    {
        Run(
            """
            Initialize-FabricLiftDirectoryIdentity
            $path = (New-Item -ItemType Directory -Path (Join-Path $PWD 'watched')).FullName
            $id = Get-FabricLiftDirectoryId $path
            $sd = Get-FabricLiftDedicatedSecurityDescriptor $path
            $bytes = [byte[]]::new($sd.BinaryLength)
            $sd.GetBinaryForm($bytes, 0)
            $watcher = [IO.FileSystemWatcher]::new($path)
            $child = $null
            try {
                $watcher.EnableRaisingEvents = $true
                if ([FabricLiftDirectoryIdentity]::ReadUsers($path, $true, $false, $id) -notcontains $PID) {
                    throw 'Expected an actual native directory reader in this process.'
                }
                [FabricLiftDirectoryIdentity]::Protect($path, $true, $false, $id, $bytes, $null)
                $child = Start-Process (Join-Path $PSHOME 'powershell.exe') -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30' -WorkingDirectory $path -PassThru -WindowStyle Hidden
                $limit = [Diagnostics.Stopwatch]::StartNew()
                while ([FabricLiftDirectoryIdentity]::ReadUsers($path, $true, $false, $id) -notcontains $child.Id) {
                    if ($limit.Elapsed.TotalSeconds -gt 10 -or $child.HasExited) { throw 'Foreign directory reader not observed.' }
                    Start-Sleep -Milliseconds 50
                }
                try { [FabricLiftDirectoryIdentity]::Protect($path, $true, $false, $id, $bytes, $null) }
                catch {
                    $cause = $_.Exception.GetBaseException()
                    if ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 32) { return }
                    throw
                }
                throw 'Foreign reader was accepted as the current worker.'
            } finally {
                if ($null -ne $child) {
                    if (-not $child.HasExited) { $child.Kill(); $child.WaitForExit() }
                    $child.Dispose()
                }
                $watcher.Dispose()
            }
            """
        );
    }

    [TestMethod]
    public void NativeRegistrationRequiresOrdinalPathAndScalarRegistryValue()
    {
        Run(
            """
            $r = [pscustomobject]@{ dataRoot = "C:\caf$([char]0xe9)"; logRoot = 'C:\logs' }
            foreach ($other in @("C:\cafe$([char]0x301)", '', [string[]]@(), [string[]]@($r.dataRoot))) {
                $runtime = [pscustomobject]@{ FabricDataRoot = $other; FabricLogRoot = $r.logRoot }
                try { Assert-FabricLiftRegisteredGeneration $r $runtime -AfterRemoval }
                catch [InvalidOperationException] {
                    if ($_.Exception.Message -like 'Registered Service Fabric roots do not match*') { continue }
                    throw
                }
                throw 'A different native path or non-scalar registry value was accepted.'
            }
            Assert-FabricLiftRegisteredGeneration $r ([pscustomobject]@{ FabricDataRoot = $r.dataRoot; FabricLogRoot = $r.logRoot })
            Assert-FabricLiftRegisteredGeneration $r ([pscustomobject]@{}) -AfterRemoval
            """
        );
    }

    [TestMethod]
    public void NativeConfigurationDoesNotTreatUnknownResultsAsAbsence()
    {
        Run(
            """
            function Import-FabricLiftServiceFabricModule { }
            function Get-ServiceFabricNodeConfiguration {
                param($TimeoutSec, $ErrorAction)
                $null
                $null
            }
            try { $null = Test-FabricLiftConfigured ([pscustomobject]@{}) -NativeOnly }
            catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq 'Could not establish native node configuration state.') { return }
                throw
            }
            throw 'Ambiguous native results passed as known configuration state.'
            """
        );
    }

    [TestMethod]
    public void KernelLeaseAttributionRequiresAnExactReciprocalConnectionOnPinnedNodes()
    {
        Run(
            """
            $nodes = @([pscustomobject]@{ name = 'Primary'; count = 2 })
            $topology = New-FabricLiftExpectedTopology $nodes
            $previous = [pscustomobject]@{ Topology = $topology; Record = [pscustomobject]@{
                leaseSockets = @('127.0.0.1:19001:100', '127.0.0.2:19001:100')
            }}
            function New-Row($State, $Address, $Port, $Remote, $RemotePort, $Created) {
                [pscustomobject]@{ Protocol = 'tcp'; Owner = 4; State = $State; Address = $Address
                    Port = $Port; Remote = $Remote; RemotePort = $RemotePort; Created = $Created }
            }
            $incoming = New-Row Established '127.0.0.1' 19001 '127.0.0.2' 49160 '200'
            $outgoing = New-Row Established '127.0.0.2' 49160 '127.0.0.1' 19001 '200'
            $cache = @{ Http = @(); Sockets = @(
                (New-Row Listen '127.0.0.1' 19001 $null $null '100')
                (New-Row Listen '127.0.0.2' 19001 $null $null '100')
                $incoming
                $outgoing
            )}
            $previous | Add-Member -NotePropertyName CodePath -NotePropertyValue (Join-Path $PWD 'Fabric\Fabric.Code')
            $cache.Processes = @{ 100 = [pscustomobject]@{
                ProcessId = 100; ExecutablePath = Join-Path $PWD 'FabricHost.exe'; CreationDate = [DateTime]::UtcNow
            }}
            $cache.Host = [pscustomobject]@{ ProcessId = 100; State = 'Running' }
            if (-not (Test-FabricLiftPreviousSocket $incoming $previous $cache)) { throw 'Exact reciprocal lease was not deferred.' }
            $outgoing.RemotePort = 19002
            if (Test-FabricLiftPreviousSocket $incoming $previous $cache) { throw 'Unrelated reciprocal socket was attributed.' }
            $outgoing.RemotePort = 19001
            $cache.Processes[100].ExecutablePath = Join-Path $PWD 'foreign\FabricHost.exe'
            if (Test-FabricLiftPreviousSocket $incoming $previous $cache) { throw 'Socket was deferred without pinned host evidence.' }
            """
        );
    }

    [TestMethod]
    public void DedicatedAclReadsNativeDescriptorsAndRejectsUntrustedWriteOrSubstitutionRights()
    {
        Run(
            """
            $file = Join-Path $PWD 'acl-probe'
            Write-FabricLiftUtf8File $file '' -CreateNew
            $sections = [Security.AccessControl.AccessControlSections]'Owner, Access'
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $fixture = [Security.AccessControl.FileSecurity]::new()
            $fixture.SetSecurityDescriptorSddlForm("O:${sid}D:P(A;;FA;;;SY)(A;;FA;;;$sid)")
            [IO.File]::SetAccessControl($file, $fixture)
            $expected = [IO.File]::GetAccessControl($file, $sections).GetSecurityDescriptorSddlForm($sections)
            $actual = (Get-FabricLiftDedicatedSecurityDescriptor $file $false).GetSddlForm($sections)
            if ($actual -cne $expected) { throw 'Filesystem owner or DACL was not read' }

            $readOnly = [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;FR;;;BU)')
            if (-not (Test-FabricLiftDedicatedAcl $readOnly)) { throw 'Read access should not imply write access' }
            $userOwner = [Security.AccessControl.RawSecurityDescriptor]::new('O:BUG:BAD:(A;;FA;;;SY)')
            if (Test-FabricLiftDedicatedAcl $userOwner) { throw 'Untrusted owner could replace DACL' }
            $create = [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;0x4;;;BU)')
            if (Test-FabricLiftDedicatedAcl $create) { throw 'Untrusted user could add root entries' }
            if (-not (Test-FabricLiftDedicatedAcl $create -Ancestor)) { throw 'Creating an unrelated sibling cannot substitute a protected ancestor' }
            $deleteChild = [Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:(A;;FA;;;SY)(A;;0x40;;;BU)')
            if (Test-FabricLiftDedicatedAcl $deleteChild -Ancestor) { throw 'Untrusted user could substitute a protected descendant' }
            """
        );
    }

    [TestMethod]
    public void HttpSysParserRejectsAnUndeclaredPrefixInServerSessionMetadata()
    {
        Run(
            """
            function Get-FabricLiftHttpRequestQueues {
                'Snapshot of HTTP service state (Request Queue View):'
                '-----------------------------------------------------'
                'Request queue name: Request queue is unnamed.'
                '    State: Active'
                '    Number of active processes attached: 1'
                '    Processes:'
                '        ID: 103, image: C:\runtime\EventStore.Service.exe'
                '    URL group ID: FF0000002000002F'
                '        State: Active'
                '        Number of registered URLs: 1'
                '        Registered URLs:'
                '            HTTP://+:30001/'
                '        Server session ID: FE00000010000017'
                '            State: Active'
                '            HTTP://127.0.0.1:30001:127.0.0.1/unrelated/'
            }
            try { $null = @(Get-FabricLiftHttpRegistrations) }
            catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq 'Could not read HTTP.sys server session state.') { return }
                throw
            }
            throw 'Parser ignored a second registration on the selected port.'
            """
        );
    }

    [TestMethod]
    public void FreshRechecksPersistentEventStoreExclusionWithoutRetirementException()
    {
        Run(
            """
            function Get-FabricLiftHostSockets { }
            function Get-FabricLiftHostPortRanges {
                [pscustomobject]@{ Start = 30001; End = 30001; Kind = 'excluded'
                    Administered = $false; Protocol = 'tcp'; Family = 'ipv4' }
            }
            $nodes = @([pscustomobject]@{ name = 'Primary'; count = 1 })
            try { Assert-FabricLiftFreshPorts $nodes }
            catch [InvalidOperationException] {
                if ($_.Exception.Message -ceq 'Fresh allocation conflicts with reserved host port 30001.') { return }
                throw
            }
            throw 'Unadministered exclusion bypassed clean provisioning preflight.'
            """
        );
    }

    private static void Run(string script)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string setup = """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            """;
        var result = harness.RunIsolatedScript(setup + "\n" + script, mockDedicatedHost: true);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
    }
}
