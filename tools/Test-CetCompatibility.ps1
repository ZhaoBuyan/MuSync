#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string]$Path,
    [Parameter(Mandatory)]
    [ValidateSet('enabled', 'disabled')]
    [string]$Expected
)

$ErrorActionPreference = 'Stop'
$stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
$pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
try {
    $cetEnabled = $false
    foreach ($entry in $pe.ReadDebugDirectory()) {
        # IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS = 20；CET_COMPAT 是扩展标志的最低位。
        # 检查真正发布的 PE，避免只检查 csproj 文本却漏掉发布参数或 SDK 行为变化。
        if ([int]$entry.Type -ne 20) { continue }
        if ($entry.DataSize -lt 4 -or $entry.DataPointer -lt 0 -or
            ([long]$entry.DataPointer + $entry.DataSize) -gt $stream.Length) {
            throw "无效的扩展 DLL 特征记录：$Path"
        }
        $stream.Position = $entry.DataPointer
        $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
        try {
            $cetEnabled = $cetEnabled -or (($reader.ReadUInt32() -band 1) -ne 0)
        } finally {
            $reader.Dispose()
        }
    }
    if ($cetEnabled -ne ($Expected -eq 'enabled')) {
        throw "CET 标志不符合发行形态：$Path，期望 $Expected，实际启用=$cetEnabled"
    }
    Write-Output "CET 验证通过：$Path ($Expected)"
} finally {
    $pe.Dispose()
    $stream.Dispose()
}
