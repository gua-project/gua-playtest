"""Check the Windows CI archive and .NET tool before granting publish permissions."""
import hashlib
import json
from pathlib import Path
import re
import shutil
import sys
from xml.etree import ElementTree as ET
from zipfile import ZipFile


def stable_version(tag):
    version = tag.removeprefix("gua-playtest-v")
    if version == tag or not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
        raise ValueError("Expected a stable gua-playtest-vX.Y.Z tag")
    return version


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def prepare(stage, version, head, output):
    evidence = json.loads((stage / "evidence.json").read_text(encoding="utf-8"))
    if evidence["head"] != head or evidence["rid"] != "win-x64":
        raise ValueError("Unexpected commit or RID")
    checks = sorted((c["placement"], c["version"]) for c in evidence["checks"]
                    if c.get("operation") == "distribution")
    if checks != [("archive", version), ("tool", version)]:
        raise ValueError("Missing archive or tool verification at the requested version")
    sums = (stage / "SHA256SUMS").read_text(encoding="utf-8").splitlines()
    package = stage / "feed" / f"Gua.Playtest.Cli.{version}.nupkg"
    archive = stage / "gua-playtest.zip"
    for file in (package, archive):
        line = f"{digest(file)}  {file.relative_to(stage).as_posix()}"
        if line not in sums or line not in evidence["checksums"]:
            raise ValueError(f"Checksum mismatch for {file.name}")
    if digest(archive) != evidence["archiveSha256"].lower():
        raise ValueError("ZIP differs from smoke evidence")
    with ZipFile(package) as tool:
        meta = ET.fromstring(tool.read("Gua.Playtest.Cli.nuspec")).find("{*}metadata")
        if (meta.findtext("{*}id") != "Gua.Playtest.Cli" or meta.findtext("{*}version") != version
                or meta.find("{*}repository").get("commit") != head
                or meta.find("{*}packageTypes/{*}packageType").get("name") != "DotnetTool"):
            raise ValueError("Wrong NuGet package identity")
        settings = ET.fromstring(tool.read("tools/net10.0/any/DotnetToolSettings.xml"))
        if [cmd.get("Name") for cmd in settings.findall("Commands/Command")] != ["gua-playtest"]:
            raise ValueError("Wrong tool command")
    output.mkdir()
    shutil.copyfile(package, output / package.name)
    asset = output / "gua-playtest-win-x64.zip"
    shutil.copyfile(archive, asset)
    (output / "SHA256SUMS").write_bytes(f"{digest(asset)}  {asset.name}\n".encode())


if __name__ == "__main__":
    tag, head = sys.argv[1:]
    version = stable_version(tag)
    stage, = Path("candidate").rglob("smoke-win-x64-*/gua-playtest.zip")
    prepare(stage.parent, version, head, Path("dist"))
