"""Build portable Windows packages for the interactive Microsoft Project M01 probe."""

import argparse
import hashlib
import os
import shutil
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
PROBE = ROOT / "client" / "Dinext.Project.DesktopProbe"
FILES = ROOT / "tools" / "m01"
ARCHITECTURES = ("x64", "x86")


def package(architecture: str, source: Path, stage: Path, destination: Path, dotnet: str, revision: str) -> Path:
    runtime = f"win-{architecture}"
    build = stage / runtime
    cache = stage / "nuget"
    subprocess.run([
        dotnet, "publish", str(source / "Dinext.Project.DesktopProbe.csproj"),
        "--configuration", "Release", "--runtime", runtime, "--self-contained", "true",
        "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true", "-p:DebugType=none", "--output", str(build),
    ], check=True, env={**os.environ, "NUGET_PACKAGES": str(cache)})
    executable = build / "Dinext.Project.DesktopProbe.exe"
    digest = hashlib.sha256(executable.read_bytes()).hexdigest()
    license_path, = (cache / f"microsoft.netcore.app.runtime.{runtime}").glob("*/LICENSE.TXT")
    readme = (FILES / "Readme.ru.txt").read_text(encoding="utf-8")
    readme = readme.replace("@ARCH@", architecture).replace("@REVISION@", revision)
    launcher = (FILES / "Start-M01.cmd").read_text(encoding="ascii")

    output = destination / f"Dinext-M01-{revision[:7]}-{architecture}.zip"
    archive_path = stage / output.name
    with ZipFile(archive_path, "w", compression=ZIP_DEFLATED, compresslevel=9) as archive:
        archive.write(executable, executable.name)
        archive.writestr("Start-M01.cmd", launcher.replace("\n", "\r\n").encode("ascii"))
        archive.writestr("Readme.ru.txt", readme.replace("\n", "\r\n").encode("utf-8-sig"))
        archive.writestr("SHA256SUMS.txt", f"{digest}  {executable.name}\n")
        archive.write(ROOT / "license.txt", "Licenses/Dinext-GPL-3.0.txt")
        archive.write(license_path, "Licenses/dotnet-LICENSE.TXT")
        archive.write(license_path.with_name("THIRD-PARTY-NOTICES.TXT"), "Licenses/dotnet-THIRD-PARTY-NOTICES.TXT")
    return archive_path.replace(output)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    destination = args.output.resolve()
    destination.mkdir(parents=True, exist_ok=True)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    with TemporaryDirectory(prefix="m01-", dir=destination) as temp:
        stage = Path(temp)
        source = shutil.copytree(PROBE, stage / "probe", ignore=shutil.ignore_patterns("obj", "bin"))
        for architecture in ARCHITECTURES:
            print(package(architecture, source, stage, destination, args.dotnet, revision))


if __name__ == "__main__":
    main()
