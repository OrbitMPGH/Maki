<#
.SYNOPSIS
  Shared GPU library discovery and CPU restore, dot-sourced by publish-embeddings.ps1 and run-eval.ps1.
#>

# Prepends CUDA 13.x + cuDNN 9.x dirs to process PATH (so other tools' DLLs cannot shadow them).
# Re-check required DLL names against onnxruntime_providers_cuda.dll imports when bumping ORT.
function Initialize-GpuLibraryPath {
  $required = @("cublas64_13.dll", "cublasLt64_13.dll", "cudnn64_9.dll")

  $cudaRoot = $env:CUDA_PATH
  if (-not $cudaRoot) { $cudaRoot = [Environment]::GetEnvironmentVariable('CUDA_PATH', 'Machine') }
  if (-not $cudaRoot) {
    $cudaRoot = Get-ChildItem "C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v*" -Directory -ErrorAction SilentlyContinue |
      Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
  }

  $candidates = @()
  if ($cudaRoot) { $candidates += (Join-Path $cudaRoot "bin\x64"), (Join-Path $cudaRoot "bin") }
  $userSite = & python -m site --user-site 2>$null
  if ($userSite) { $candidates += (Join-Path $userSite "nvidia\cudnn\bin") }
  $candidates += (Get-ChildItem "C:\Program Files\Python*\Lib\site-packages\nvidia\cudnn\bin" -Directory -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

  $resolved = [ordered]@{}
  $validDirs = @($candidates | Where-Object { $_ -and (Test-Path $_) })
  foreach ($dll in $required) {
    foreach ($dir in $validDirs) {
      if (Test-Path (Join-Path $dir $dll)) { $resolved[$dll] = $dir; break }
    }
  }

  $missing = @($required | Where-Object { -not $resolved.Contains($_) })
  if ($missing) {
    throw @"
Cannot find $($missing -join ', ') for the CUDA build.
Searched:
$($candidates | Where-Object { $_ } | ForEach-Object { "  $_" } | Out-String)
Install the CUDA 13.x toolkit (winget install --id Nvidia.CUDA) and cuDNN 9.x (pip install
nvidia-cudnn-cu13, or NVIDIA's installer). Re-run without -Cuda to build on the CPU instead.
"@
  }

  $prepend = @($resolved.Values | Select-Object -Unique)
  $env:PATH = ($prepend -join ';') + ';' + $env:PATH
  foreach ($dll in $required) { Write-Host "  $dll -> $($resolved[$dll])" }
}

# Restores Maki.Metadata back to CPU ONNX Runtime after a sticky -p:MakiOnnxGpu=true restore.
function Restore-CpuOnnxRuntime {
  $csproj = Join-Path (Split-Path $PSScriptRoot -Parent) "src\Maki.Metadata\Maki.Metadata.csproj"
  $prev = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try { & dotnet restore $csproj --force --nologo -v q | Out-Host } finally { $ErrorActionPreference = $prev }
  if ($LASTEXITCODE -ne 0) {
    Write-Warning "Could not restore Maki.Metadata back to the CPU ONNX Runtime. Run: dotnet restore `"$csproj`" --force"
  }
}
