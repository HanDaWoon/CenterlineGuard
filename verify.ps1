param(
    [string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II",
    [string]$Dll = (Join-Path $PSScriptRoot 'dist\CenterlineGuard\CenterlineGuard.dll')
)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data\Managed'
foreach ($name in 'Unity.Mathematics', 'Colossal.Mathematics', 'Unity.Collections', 'Unity.Entities', 'Game') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $managed "$name.dll"))
}
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Dll).Path)
$geometry = $mod.GetType('CenterlineGuard.CenterlineGeometry', $true)
$binding = [Reflection.BindingFlags]'Static, NonPublic'
$crosses = $geometry.GetMethod('CrossesMarking', $binding).CreateDelegate(
    [Func[Colossal.Mathematics.Bezier4x3, Colossal.Mathematics.Bezier4x3, bool]])
$isPaint = $geometry.GetMethod('IsCenterlinePrefab', $binding).CreateDelegate([Func[string,bool]])

foreach ($name in 'EU Car Center Line - Multi Lane','NA Car Center Line - Single Lane','NA Highway Center Line',
        'NA Highway Center Line - Passing Both','NA Highway Center Line - Passing One') {
    if (!$isPaint.Invoke($name)) { throw "The DLL missed a centerline prefab: $name" }
}
foreach ($name in 'NA Car Lane Line','NA Car Stop Line','NA Car Bay Line','NA Car Yield Line','NA Parking Cross Line','') {
    if ($isPaint.Invoke($name)) { throw "The DLL matched a non-centerline marking: $name" }
}

function To-Curve($points) {
    $v = @(foreach ($p in $points) { [Unity.Mathematics.float3]::new($p[0], $p[1], $p[2]) })
    return [Colossal.Mathematics.Bezier4x3]::new($v[0],$v[1],$v[2],$v[3])
}

function Check-Curve($label, $drive, $paint, [bool]$expected) {
    $actual = $crosses.Invoke((To-Curve $drive), (To-Curve $paint))
    if ($actual -ne $expected) { throw "$label expected $expected, compiled DLL returned $actual" }
}

$stripe = @((-12,0,0),(-4,0,0),(4,0,0),(12,0,0))
$departs = @((0,0,-9),(0,0,-6),(0,0,-3),(1,0,2))
Check-Curve 'Roadside departure crossing paint' $departs $stripe $true
Check-Curve 'Reversed entry and paint direction' ($departs[3..0]) ($stripe[3..0]) $true
Check-Curve 'Same-side departure' @((0,0,-9),(0,0,-6),(0,0,-3),(1,0,-2)) $stripe $false
Check-Curve 'Gap past paint end' @((13,0,-9),(13,0,-6),(13,0,-3),(13,0,2)) $stripe $false
Check-Curve 'Raised roadway' @((0,4,-9),(0,4,-6),(0,4,-3),(1,4,2)) $stripe $false
Check-Curve 'Ends on paint' @((0,0,-9),(0,0,-6),(0,0,-3),(0,0,0)) $stripe $false
Check-Curve 'Endpoint contact followed by an interior crossing' @((-4,0,0),(-2,0,-3),(2,0,-3),(4,0,2)) $stripe $true
Check-Curve 'Elevated contact followed by a same-level crossing' @((-4,3,-1),(-2,3,3),(2,0,3),(4,0,-1)) $stripe $true
Check-Curve 'Tangential contact only' @((-4,0,3),(-2,0,-1),(2,0,-1),(4,0,3)) $stripe $false
Write-Output 'Paint names and synthetic driveway geometry passed.'

# Invoke both the compiled mutation and the game's actual connection predicate.
$graph = $mod.GetType('CenterlineGuard.GraphFilter', $true)
$canReuse = $graph.GetMethod('CanReuseOrigin',$binding).CreateDelegate([Func[Game.Net.CarLane,bool]])
$candidate = [Game.Net.CarLane]::new()
$candidate.m_Flags = [Game.Net.CarLaneFlags]::Forward
foreach ($point in 0..255) {
    $candidate.m_BlockageStart = $point
    $candidate.m_BlockageEnd = $point
    if ($canReuse.Invoke($candidate)) { throw "Fallback accepted a point closure at $point." }
}
$candidate.m_BlockageEnd = 0
if (!$canReuse.Invoke($candidate)) { throw 'A legal fallback must remain available.' }
$candidate.m_Flags = $candidate.m_Flags -bor [Game.Net.CarLaneFlags]::Forbidden
if ($canReuse.Invoke($candidate)) { throw 'A fallback cannot start on a prohibited lane.' }
Write-Output 'Verified 256 point closures, an open lane and a prohibited fallback origin.'
$filter = $graph.GetMethod('StripMotor', $binding)
$losesEdge = $graph.GetMethod('LosesEdge', $binding).CreateDelegate(
    [Func[Game.Pathfind.PathMethod,Game.Pathfind.PathMethod,bool]])
$road = [Game.Pathfind.PathMethod]::Road
$track = [Game.Pathfind.PathMethod]::Track
if (!$losesEdge.Invoke($road, 0) -or $losesEdge.Invoke(($road -bor $track), $track) -or
    $losesEdge.Invoke(0, 0) -or $losesEdge.Invoke($road, $road)) {
    throw 'Edge creation must retain every existing ID, with a follow-up update only for a masked-out edge'
}
$instance = [Reflection.BindingFlags]'Public, NonPublic, Instance'
$executorType = [Game.Pathfind.PathSpecification].Assembly.GetType('Game.Pathfind.PathfindJobs+PathfindExecutor', $true)
$executor = [Activator]::CreateInstance($executorType)
$disallow = $executorType.GetMethod('DisallowConnection', $instance)
$itemFlags = [Enum]::ToObject($disallow.GetParameters()[1].ParameterType, [byte]0)
$motor = [Game.Pathfind.PathMethod]'Road, MediumRoad, Taxi, Offroad'
$all = [Game.Pathfind.PathMethod][uint16]::MaxValue
foreach ($method in [Enum]::GetValues([Game.Pathfind.PathMethod])) {
    $primary = [Game.Pathfind.PathSpecification]::new()
    $primary.m_Methods = $method
    $primary.m_Length = 17
    $secondary = [Game.Pathfind.PathSpecification]::new()
    $secondary.m_Methods = $all
    $secondary.m_Length = 31
    $specs = [object[]]@($primary, $secondary)
    $filter.Invoke($null, $specs)
    $blocked = ([int]$method -band [int]$motor) -ne 0
    $expected = if ($blocked) { 0 } else { [int]$method }
    if ([int]$specs[0].m_Methods -ne $expected -or
        [int]$specs[1].m_Methods -ne ([int]$all -bxor [int]$motor) -or
        $specs[0].m_Length -ne 17 -or $specs[1].m_Length -ne 31) {
        throw "Incorrect primary/secondary specification filtering for $method"
    }
    if (!$blocked) { continue }
    $parameters = [Game.Pathfind.PathfindParameters]::new()
    $parameters.m_Methods = $method
    $executorType.GetField('m_Parameters', $instance).SetValue($executor,$parameters)
    foreach ($specification in $specs) {
        $arguments = [object[]]@($method, $itemFlags, $specification, [Game.Pathfind.EdgeFlags]0, [Unity.Entities.Entity]::Null)
        if (!$disallow.Invoke($executor,$arguments)) { throw "Vanilla accepted a filtered $method specification" }
    }
    $arguments[2] = $primary
    if ($disallow.Invoke($executor,$arguments)) { throw "Vanilla rejected the restored $method specification" }
}

# The lane graph preserves its edge IDs for edits. The endpoint filter must
# still reject explicit path targets that would start inside a masked driveway.
$endpoint = $mod.GetType('CenterlineGuard.GraphFilter+EndpointMethods', $true)
$endpointCtor = $endpoint.GetConstructors($instance) | Where-Object { $_.GetParameters().Count -eq 4 }
$rejects = $endpoint.GetMethod('Rejects', $instance)
$pedestrian = [Game.Pathfind.PathMethod]::Pedestrian
$bicycle = [Game.Pathfind.PathMethod]::Bicycle
$primaryFlags = [Game.Pathfind.EdgeFlags]::Forward
$secondaryFlags = $primaryFlags -bor [Game.Pathfind.EdgeFlags]::Secondary
$primaryOnly = $endpointCtor.Invoke([object[]]@($motor, $pedestrian, [Game.Pathfind.PathMethod]0, $road))
$secondaryOnly = $endpointCtor.Invoke([object[]]@([Game.Pathfind.PathMethod]0, $road, $motor, $track))
$both = $endpointCtor.Invoke([object[]]@($motor, [Game.Pathfind.PathMethod]0, $motor, $bicycle))

function Check-Endpoint($restriction, [Game.Pathfind.PathMethod]$requested, [Game.Pathfind.EdgeFlags]$flags, [bool]$expected) {
    $actual = $rejects.Invoke($restriction, [object[]]@($requested, $flags))
    if ($actual -ne $expected) { throw "Unexpected endpoint decision for $requested with $flags. Expected rejection=$expected." }
}

foreach ($method in [Enum]::GetValues([Game.Pathfind.PathMethod])) {
    $blocked = ([int]$method -band [int]$motor) -ne 0
    Check-Endpoint $primaryOnly $method $primaryFlags $blocked
    Check-Endpoint $primaryOnly $method $secondaryFlags $false
    Check-Endpoint $secondaryOnly $method $primaryFlags $false
    Check-Endpoint $secondaryOnly $method $secondaryFlags $blocked
    Check-Endpoint $both $method $primaryFlags $blocked
    Check-Endpoint $both $method $secondaryFlags $blocked
}
Check-Endpoint $primaryOnly ($road -bor $pedestrian) $primaryFlags $false
Check-Endpoint $secondaryOnly ($road -bor $track) $secondaryFlags $false
Check-Endpoint $both ($road -bor $bicycle) $secondaryFlags $false
Check-Endpoint $both ($road -bor $bicycle) $primaryFlags $true
Check-Endpoint $both ($road -bor $track) $secondaryFlags $true

# An explicit ID bypasses normal edge-method selection. Even a different
# motor method must not seed a masked edge. Keep remaining modes and sides.
$motors = [Game.Pathfind.PathMethod[]]@('Road','MediumRoad','Taxi','Offroad')
foreach ($removed in $motors) {
    $masked = $endpointCtor.Invoke([object[]]@($removed, $pedestrian, $removed, $track))
    foreach ($requested in $motors) {
        Check-Endpoint $masked $requested $primaryFlags $true
        Check-Endpoint $masked $requested $secondaryFlags $true
        Check-Endpoint $masked ($requested -bor $pedestrian) $primaryFlags $false
        Check-Endpoint $masked ($requested -bor $track) $secondaryFlags $false
        Check-Endpoint $masked ($requested -bor $track) $primaryFlags $true
        Check-Endpoint $masked ($requested -bor $pedestrian) $secondaryFlags $true
    }
}
Write-Output 'Verified explicit endpoints across primary/secondary edges, motor methods and mixed-mode requests.'

$null = [Reflection.Assembly]::LoadFrom((Join-Path $managed 'Colossal.Mono.Cecil.dll'))
$resolver = [Colossal.Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($managed)
$resolver.AddSearchDirectory((Split-Path (Resolve-Path -LiteralPath $Dll).Path))
$reader = [Colossal.Mono.Cecil.ReaderParameters]::new()
$reader.AssemblyResolver = $resolver
$module = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $Dll).Path, $reader)
try {
    $types = @($module.GetTypeReferences() | Where-Object { $_.Scope.Name -match '^(Game$|Unity|Colossal|0Harmony)' })
    $members = @($module.GetMemberReferences() | Where-Object { $_.DeclaringType.Scope.Name -match '^(Game$|Unity|Colossal|0Harmony)' })
    foreach ($reference in $types + $members) {
        if ($null -eq $reference.Resolve()) { throw "Unresolved reference $reference" }
    }
    $game = $resolver.Resolve(($module.AssemblyReferences | Where-Object Name -eq Game)).MainModule
    # The transpiler expects a unique queue call for each native modification.
    $lanes = $game.GetType('Game.Pathfind.LanesModifiedSystem').Methods | Where-Object Name -eq OnUpdate
    foreach ($kind in 'CreateAction','UpdateAction','DeleteAction') {
        $sites = @($lanes.Body.Instructions | Where-Object {
            $_.Operand.Name -eq 'Enqueue' -and $_.Operand.DeclaringType.FullName -eq 'Game.Pathfind.PathfindQueueSystem' -and
            ($_.Operand.Parameters.ParameterType.Name -join ',') -eq "$kind,JobHandle"
        })
        if ($sites.Count -ne 1) { throw "Unexpected number of native calls to Enqueue($kind,JobHandle)." }
    }
    $job = $game.GetType('Game.Pathfind.ModificationJobs/CreateEdgesJob').Methods | Where-Object Name -eq Execute
    foreach ($field in 'm_Specification','m_SecondarySpecification') {
        $check = $job.Body.Instructions | Where-Object {
            $_.Operand.Name -eq $field -and $_.Next.Operand.Name -eq 'm_Methods' -and $_.Next.Next.OpCode.Name -like 'brfalse*'
        }
        if (!$check) { throw "Installed game no longer skips initial zero-method edges for $field" }
    }
    $nativeUpdate = $game.GetType('Game.Pathfind.UnsafePathfindData').Methods | Where-Object Name -eq UpdateEdge
    $writesSpec = $nativeUpdate.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'stfld' -and $_.Operand.Name -eq 'm_Specification' }
    if (!$writesSpec -or ($nativeUpdate.Body.Instructions.Operand.Name -contains 'DestroyEdge')) {
        throw 'Installed game no longer updates an existing edge specification in place'
    }
    $queue = $game.GetType('Game.Pathfind.PathfindQueueSystem').Methods | Where-Object Name -eq OnUpdate
    foreach ($operation in 'Peek','Dequeue') {
        if (!($queue.Body.Instructions | Where-Object { $_.Operand.Name -eq 'm_ModificationTypes' -and $_.Next.Operand.Name -eq $operation })) {
            throw "Installed game modification queue has no $operation"
        }
    }
    $setup = $game.GetType('Game.Simulation.PathfindSetupSystem').Methods | Where-Object Name -eq CompleteSetup
    $preparedSignature = 'PathfindAction,Entity,JobHandle,UInt32,Object,Boolean'
    $preparedCalls = @($setup.Body.Instructions | Where-Object {
        $_.Operand.DeclaringType.FullName -eq 'Game.Pathfind.PathfindQueueSystem' -and $_.Operand.Name -eq 'Enqueue' -and
        ($_.Operand.Parameters.ParameterType.Name -join ',') -eq $preparedSignature
    })
    $setupCompletion = @($setup.Body.Instructions | Where-Object {
        $_.Operand.DeclaringType.FullName -eq 'Unity.Jobs.JobHandle' -and $_.Operand.Name -eq 'Complete'
    })
    if ($preparedCalls.Count -ne 1 -or $setupCompletion.Count -eq 0 -or $setupCompletion[0].Offset -ge $preparedCalls[0].Offset) {
        throw 'Installed game did not complete path setup before the prepared path enqueue call'
    }
    $graphMethods = $module.GetType('CenterlineGuard.GraphFilter').Methods
    $fallback = $graphMethods | Where-Object Name -eq TryCurrentOrigin
    if ($fallback.Body.Instructions.Operand.Name -notcontains 'CanReuseOrigin') { throw 'Fallback omitted lane availability checks.' }
    $preparedPrefix = $graphMethods | Where-Object Name -eq FilterPreparedPath
    if (($preparedPrefix.Parameters.ParameterType.Name -join ',') -ne 'PathfindQueueSystem,PathfindAction,JobHandle' -or
        ($preparedPrefix.Parameters.Name -join ',') -ne '__instance,__0,__2' -or $preparedPrefix.ReturnType.Name -ne 'Void') {
        throw 'Endpoint filter must accept the native instance, action and dependency without replacing enqueue'
    }
    foreach ($field in 'm_StartTargets','m_EndTargets') {
        if ($preparedPrefix.Body.Instructions.Operand.Name -notcontains $field) {
            throw "Endpoint filter omitted $field"
        }
    }
    $load = $module.GetType('CenterlineGuard.Mod').Methods | Where-Object Name -eq OnLoad
    $registeredHooks = @($load.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ldstr' } | ForEach-Object Operand)
    foreach ($hook in 'BeginPreparedPaths','EndPreparedPaths','FilterPreparedPath') {
        if ($graphMethods.Name -notcontains $hook -or $registeredHooks -notcontains $hook) {
            throw "Missing scoped endpoint hook $hook"
        }
    }
    $wrappers = $module.GetType('CenterlineGuard.GraphFilter').Methods | Where-Object Name -eq Enqueue
    foreach ($name in 'CreateAction','UpdateAction') {
        $wrapper = $wrappers | Where-Object { $_.Parameters[1].ParameterType.Name -eq $name }
        foreach ($field in 'm_Specification','m_SecondarySpecification') {
            if (!($wrapper.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ldflda' -and $_.Operand.Name -eq $field })) {
                throw "$name does not pass $field by reference to the filter"
            }
        }
        if ($wrapper.Body.Instructions.Operand.Name -notcontains 'Filter') { throw "$name is missing Filter" }
        $enqueued = @($wrapper.Body.Instructions | Where-Object { $_.Operand.DeclaringType.Name -eq 'PathfindQueueSystem' -and $_.Operand.Name -eq 'Enqueue' } |
            ForEach-Object { $_.Operand.Parameters[0].ParameterType.Name })
        $expectedOrder = if ($name -eq 'CreateAction') { 'CreateAction,UpdateAction' } else { 'UpdateAction' }
        if (($enqueued -join ',') -ne $expectedOrder) { throw "Unexpected modification order in $name" }
    }
    Write-Output "Resolved $($types.Count) types and $($members.Count) members. Verified graph specifications, FIFO create/update, and filtering completed path endpoints before enqueue."
} finally {
    $module.Dispose()
    $resolver.Dispose()
}
