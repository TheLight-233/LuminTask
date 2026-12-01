#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ManagedDirectory,
    [Parameter(Mandatory)][string]$Cecil,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
Add-Type -Path $Cecil

function Encode-Type($Type) {
    if ($Type -is [Mono.Cecil.GenericParameter]) { return @{ parameter = $Type.Position } }
    if ($Type -is [Mono.Cecil.ArrayType] -or $Type -is [Mono.Cecil.PointerType] -or $Type -is [Mono.Cecil.ByReferenceType]) {
        return @{ name = 'System.IntPtr'; reference = $Type -isnot [Mono.Cecil.PointerType] }
    }
    if ($Type -is [Mono.Cecil.GenericInstanceType]) {
        return @{ name = $Type.ElementType.FullName; arguments = @($Type.GenericArguments | ForEach-Object { Encode-Type $_ }) }
    }
    return @{ name = $Type.FullName; reference = !$Type.IsValueType }
}

$definitions = @{}
$idleReturnCallers = [Collections.Generic.HashSet[string]]::new()

function Read-Types($Types, $ReadsLuminTask) {
    foreach ($type in $Types) {
        if ($type.Name -eq '<Module>') { continue }
        $definitions[$type.FullName] = @{
            value = $type.IsValueType
            abstract = $type.IsAbstract
            explicit = $type.IsExplicitLayout
            pack = $type.PackingSize
            prescribed = $type.ClassSize
            parent = if ($type.BaseType) { Encode-Type $type.BaseType }
            interfaces = @($type.Interfaces | ForEach-Object { $_.InterfaceType.FullName })
            fields = @($type.Fields | Where-Object { !$_.IsStatic } | ForEach-Object {
                @{ name = $_.Name; offset = $_.Offset; type = Encode-Type $_.FieldType }
            })
        }

        if ($ReadsLuminTask) {
            foreach ($method in $type.Methods) {
                if (!$method.HasBody) { continue }
                foreach ($instruction in $method.Body.Instructions) {
                    $callee = $instruction.Operand
                    if ($callee -is [Mono.Cecil.MethodReference] -and $callee.Name -eq 'Return' -and
                        $callee.DeclaringType.FullName -eq 'LuminThread.Utility.LuminTaskIdleCache') {
                        [void]$idleReturnCallers.Add("$($type.FullName)::$($method.Name)")
                    }
                }
            }
        }

        Read-Types $type.NestedTypes $ReadsLuminTask
    }
}

Get-ChildItem -LiteralPath $ManagedDirectory -Filter '*.dll' -File | ForEach-Object {
    $module = [Mono.Cecil.ModuleDefinition]::ReadModule($_.FullName)
    try {
        $readsLuminTask = $_.Name -eq 'LuminTask.dll' -or 'LuminTask' -in $module.AssemblyReferences.Name
        Read-Types $module.Types $readsLuminTask
    }
    finally { $module.Dispose() }
}

@{ types = $definitions; idleReturnCallers = @($idleReturnCallers | Sort-Object) } |
    ConvertTo-Json -Depth 40 -Compress | Set-Content -Encoding utf8 -LiteralPath $Output
