param (
    [Parameter(Mandatory=$true)]
    [string]$packageVersion
)

# Nombres de archivos a publicar
$projectNames = @("LogicAnalyzer", "TerminalCapture")
$mergedName = "all-in-one_$packageVersion"

# Paths are relative to this script's folder, not the current directory, so running it from elsewhere
# neither fails the builds nor wipes that folder's siblings (F191).

# Crear la carpeta de paquetes si no existe
$packagesDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\Packages"))
if (-not (Test-Path $packagesDir)) {
    New-Item -ItemType Directory -Path $packagesDir
}

# Limpia las subcarpetas carpeta de paquetes
Get-ChildItem -Path $packagesDir -Directory | Remove-Item -Recurse -Force

# Crea la carpeta de mezcla si no existe
$mergedDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\Merged"))
if (-not (Test-Path $mergedDir)) {
    New-Item -ItemType Directory -Path $mergedDir
}

# Limpia la carpeta de mezcla
Get-ChildItem -Path $mergedDir -Directory | Remove-Item -Recurse -Force

foreach($projectName in $projectNames)
{
    # Publicar cada proyecto
    Write-Host "Publicando proyecto: $projectName"

    # Nombre del paquete
    $packageName = $projectName.ToLower() + "_" + $packageVersion

    # Ruta al archivo .csproj del proyecto que deseas publicar
    $projectPath = Join-Path $PSScriptRoot "$projectName\$projectName.csproj"

    # Leer la versión del framework desde el archivo .csproj
    [xml]$csproj = Get-Content $projectPath
    $targetFramework = $csproj.Project.PropertyGroup.TargetFramework

    # Ruta a la carpeta de publicación
    $publishDir = Join-Path $PSScriptRoot "$projectName\bin\Release\$targetFramework\publish"

    # Limpiar la carpeta de publicación
    if (Test-Path $publishDir) {
        Remove-Item -Recurse -Force $publishDir
    }

    # Compilar el proyecto
    dotnet build $projectPath -c Release
    # Stop on a failed build rather than packaging an empty or stale output (F191).
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed for $projectName (exit code $LASTEXITCODE)" }

    # Obtener todos los perfiles de publicación
    $profiles = Get-ChildItem -Path (Join-Path $PSScriptRoot $projectName) -Recurse -Filter "*.pubxml" | Select-Object -ExpandProperty FullName

    # Publicar usando cada perfil
    foreach ($profile in $profiles) {
        $profileName = [System.IO.Path]::GetFileNameWithoutExtension($profile)
        Write-Host "Publicando perfil: $profileName"
        dotnet publish $projectPath -c Release -p:PublishProfile=$profileName
        # Stop on a failed publish (F191).
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $projectName, profile $profileName (exit code $LASTEXITCODE)" }
    }

    # Empaquetar los resultados
    $publishSubDirs = Get-ChildItem -Path $publishDir -Directory
    foreach ($subDir in $publishSubDirs) {
        $architecture = $subDir.Name
        $zipPath = "$packagesDir\$packageName-$architecture.zip"

        Write-Host "Copia de $subDir a $mergedDir\$architecture"

        # Copiar los archivos a la carpeta de mezcla
        # Without overwriting: a file already merged from an earlier project is kept. Otherwise TerminalCapture's
        # Roslyn 4.10 DLLs (via Terminal.Gui) replace the GUI's 4.12 ones and the decoders fail to load. Keep
        # LogicAnalyzer first in $projectNames so the GUI's copies win; 4.12 also satisfies TerminalCapture (F190).
        $mergedArchDir = Join-Path $mergedDir $architecture
        Get-ChildItem -LiteralPath $subDir.FullName -Recurse -File | ForEach-Object {
            $relativePath = $_.FullName.Substring($subDir.FullName.Length).TrimStart('\', '/')
            $mergedFile = Join-Path $mergedArchDir $relativePath
            if (-not (Test-Path -LiteralPath $mergedFile)) {
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $mergedFile) | Out-Null
                Copy-Item -LiteralPath $_.FullName -Destination $mergedFile
            }
        }

        Write-Host "Empaquetando $subDir en $zipPath"

        # Eliminar el archivo ZIP si ya existe
        if (Test-Path $zipPath) {
            Remove-Item -Force $zipPath
        }

        # Excluir los paquetes de Windows
        if ($architecture -notmatch "win") {
            # Convertir las rutas a formato WSL
            $wslPath = wsl -e bash -c "wslpath -a '$($subDir.FullName)'"
            $wslZipPath = wsl -e bash -c "wslpath -a '$zipPath'"

            # Usar WSL para empaquetar y establecer el atributo de ejecutable
            # Paths quoted so spaces survive bash, and a failed zip stops the script (F191).
            wsl -e bash -c "cd '$wslPath' && chmod +x '$projectName' && zip -r '$wslZipPath' ."
            if ($LASTEXITCODE -ne 0) { throw "Packaging $zipPath failed (exit code $LASTEXITCODE)" }
        } else {
            # Stop here too. It takes both: some of its errors stop a script only with -ErrorAction Stop, and in
            # Windows PowerShell others only inside a try.
            try { Compress-Archive -Path "$($subDir.FullName)\*" -DestinationPath $zipPath -ErrorAction Stop }
            catch { throw "Packaging $zipPath failed: $_" }
        }
    }

}

# Empaquetar los resultados en un solo archivo por arquitectura
$mergedSubDirs = Get-ChildItem -Path $mergedDir -Directory
foreach ($subDir in $mergedSubDirs) {
    $architecture = $subDir.Name
    $zipPath = "$packagesDir\$mergedName-$architecture.zip"

    Write-Host "Empaquetando $($subDir.FullName) en $zipPath"

    # Eliminar el archivo ZIP si ya existe
    if (Test-Path $zipPath) {
        Remove-Item -Force $zipPath
    }

    # Excluir los paquetes de Windows
    if ($architecture -notmatch "win") {
        # Convertir las rutas a formato WSL
        $wslPath = wsl -e bash -c "wslpath -a '$($subDir.FullName)'"
        $wslZipPath = wsl -e bash -c "wslpath -a '$zipPath'"

        # Usar WSL para empaquetar y establecer el atributo de ejecutable de todos los archivos que coincidan con el nombre del proyecto
        # Paths quoted so spaces survive bash, and a failed zip stops the script (F191).
        wsl -e bash -c "cd '$wslPath' && chmod +x $projectNames && zip -r '$wslZipPath' ."
        if ($LASTEXITCODE -ne 0) { throw "Packaging $zipPath failed (exit code $LASTEXITCODE)" }

    } else {
        try { Compress-Archive -Path "$($subDir.FullName)\*" -DestinationPath $zipPath -ErrorAction Stop }
        catch { throw "Packaging $zipPath failed: $_" }
    }
}

# Limpiar carpeta de mezcla
Get-ChildItem -Path $mergedDir -Directory | Remove-Item -Recurse -Force