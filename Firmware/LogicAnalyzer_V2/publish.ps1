param (
    # Optional, so the default below is used instead of prompting (F81).
    [Parameter(Mandatory=$false)]
    [string]$packageName = "LogicAnalyzer"
)

# Paths are relative to this script's folder, not the current directory, so running it from elsewhere does not wipe
# that folder's publish and build directories (F81).
$originalLocation = Get-Location

# Define board types and turbo mode options
$boardTypes = @("BOARD_PICO", "BOARD_PICO_W", "BOARD_PICO_W_WIFI", "BOARD_ZERO", "BOARD_PICO_2")
$turboModes = @("0", "1")

# Paths from settings.json
$cmakePath = "${env:USERPROFILE}/.pico-sdk/cmake/v3.28.6/bin/cmake"
$ninjaPath = "${env:USERPROFILE}/.pico-sdk/ninja/v1.12.1/ninja"
$picoSdkPath = "${env:USERPROFILE}/.pico-sdk/sdk/2.0.0"
$picoToolchainPath = "${env:USERPROFILE}/.pico-sdk/toolchain/13_2_Rel1"

# Get the number of processors
$processorCount = [Environment]::ProcessorCount

# Create the publish directory if it doesn't exist
$publishDir = Join-Path $PSScriptRoot "publish"
# A build folder of this script's own: it is wiped for each board, and CMake remembers in it the board and turbo mode
# given below, which in the folder everyday builds use would override LogicAnalyzer_Build_Settings.cmake from then on
$buildDir = Join-Path $PSScriptRoot "build\publish"
if (-Not (Test-Path -Path $publishDir)) {
    New-Item -ItemType Directory -Path $publishDir
} else {
    # Clear the publish directory
    Remove-Item -Recurse -Force "$publishDir\*"
}

# The caller's environment, put back at the end: run in a session, this script otherwise left its tools first on the PATH
$originalSdkPath = $env:PICO_SDK_PATH
$originalToolchainPath = $env:PICO_TOOLCHAIN_PATH
$originalPath = $env:Path

try {
    # Set environment variables
    $env:PICO_SDK_PATH = $picoSdkPath
    $env:PICO_TOOLCHAIN_PATH = $picoToolchainPath
    $env:Path = "${env:USERPROFILE}/.pico-sdk/toolchain/13_2_Rel1/bin;${env:USERPROFILE}/.pico-sdk/picotool/2.0.0/picotool;${env:USERPROFILE}/.pico-sdk/cmake/v3.28.6/bin;${env:USERPROFILE}/.pico-sdk/ninja/v1.12.1;${env:Path}"

    # Loop through each board type and turbo mode combination
    foreach ($boardType in $boardTypes) {
        foreach ($turboMode in $turboModes) {
            # Skip turbo mode for BOARD_PICO_W variants
            if ($turboMode -eq "1" -and ($boardType -eq "BOARD_PICO_W" -or $boardType -eq "BOARD_PICO_W_WIFI")) {
                continue
            }

            # Clean the build directory, if there is one. A file that cannot be deleted stops the script, rather than leaving
            # the last board's build there
            if (Test-Path -Path $buildDir) {
                Remove-Item -Recurse -Force $buildDir -ErrorAction Stop
            }
            New-Item -ItemType Directory -Path $buildDir -ErrorAction Stop
            Set-Location -Path $buildDir -ErrorAction Stop

            # Run the CMake configuration command. The board and turbo mode are given here, not written to
            # LogicAnalyzer_Build_Settings.cmake, which is under source control
            & $cmakePath -G "Ninja" "-DBOARD_TYPE=$boardType" "-DTURBO_MODE=$turboMode" $PSScriptRoot
            # Stop on failure with a non-zero exit code; the finally below goes back to the caller's folder (F81).
            if ($LASTEXITCODE -ne 0) {
                Write-Host "Error: CMake configuration failed for $boardType with Turbo $turboMode"
                exit 1
            }

            # Run the CMake build command
            & $cmakePath --build . --config Release -- -j $processorCount
            if ($LASTEXITCODE -ne 0) {
                Write-Host "Error: build failed for $boardType with Turbo $turboMode"
                exit 1
            }

            # Check if the .uf2 file exists before moving it
            $uf2File = "LogicAnalyzer.uf2"
            if (Test-Path -Path $uf2File) {
                # Determine the final binary name
                if ($turboMode -eq "1") {
                    $binaryName = "${packageName}_${boardType}_Turbo.uf2"
                } else {
                    $binaryName = "${packageName}_${boardType}.uf2"
                }

                # Move the generated .uf2 file
                Move-Item -Path $uf2File -Destination (Join-Path $publishDir $binaryName)
            } else {
                Write-Host "Error: $uf2File not found for $boardType with Turbo $turboMode"
                # A missing image is a failed build too (F81).
                exit 1
            }

            # Return to the root directory
            # (the caller's folder, which need not be the script's (F81))
            # PowerShell cannot delete the build directory, for the next board, from inside it
            Set-Location -Path $originalLocation
        }
    }
} catch {
    # Thrown again, because an error such as CMake not being found would otherwise end the script with exit code 0
    throw
} finally {
    # However the script ends: done, failed or Ctrl+C. The caller's folder need not be the script's (F81)
    Set-Location -Path $originalLocation
    $env:PICO_SDK_PATH = $originalSdkPath
    $env:PICO_TOOLCHAIN_PATH = $originalToolchainPath
    $env:Path = $originalPath
}

# Compress the .uf2 files and delete the originals
# (a foreach statement, not ForEach-Object: thrown from that, an error would end the script with exit code 0)
foreach ($image in Get-ChildItem -Path $publishDir -Filter *.uf2) {
    $zipFileName = "$($image.BaseName).zip"
    # Stop if it fails, rather than delete the image that was not packed. It takes both -ErrorAction Stop and
    # the try: in Windows PowerShell each stops for errors that the other does not.
    try { Compress-Archive -Path $image.FullName -DestinationPath "$publishDir\$zipFileName" -ErrorAction Stop }
    catch { throw "Packaging $zipFileName failed: $_" }
    Remove-Item -Path $image.FullName
}