#!/usr/bin/env bash
# Use the separately installed native Codex binary, a local Godot .NET editor
# and the Release test build. Only the model response is synthetic.
set -euo pipefail
unset CODEX_API_KEY OPENAI_API_KEY PLAYTEST_FIXTURE_NETWORK_KEY
: "${GUA_CODEX_TEST_BINARY:?Set GUA_CODEX_TEST_BINARY to the native Codex 0.150.1 path}"
if [[ $(uname -sm) != "Linux x86_64" || $# != 1 || $1 != /* || ! -x $1 ]]; then
    echo "Usage on Linux x64: bash scripts/test-codex-godot.sh /absolute/path/to/Godot-4.7-mono" >&2
    exit 2
fi
cd "$(dirname "$0")/.."
test_dll=tests/Gua.Playtest.Foundation.Tests/bin/Release/net10.0/Gua.Playtest.Foundation.Tests.dll
[[ -f "$test_dll" ]] || { echo "Run the Release build first." >&2; exit 2; }
mkdir -p artifacts/fixture-engines
stage=$(mktemp -d "$PWD/artifacts/fixture-engines/codex.XXXXXXXX")
echo "Staging $stage"
project="$stage/project"
mkdir "$project"
echo '<Project />' > "$stage/Directory.Build.props"
source_dir=tests/fixtures/playtest/engines/godot
cp tests/Shared/{FixtureGame,FixtureFaults}.cs "$source_dir"/{Room.cs,Room.tscn,project.godot} "$project"
cp "$source_dir/FixtureRoom.csproj.template" "$project/FixtureRoom.csproj"
dotnet build "$project/FixtureRoom.csproj" -c Debug
export PLAYTEST_FIXTURE_DESCRIPTOR="$stage/fixture.json"
python3 - "$project" "$1" <<'PY'
import json, os, pathlib, shutil, sys
project, editor = map(pathlib.Path, sys.argv[1:])
assets, = project.rglob("project.assets.json")
packages = json.loads(assets.read_text())["packageFolders"]
output = project / ".godot/mono/temp/bin/Debug"
for package, name in [("gua.core", "libgua.so"), ("gua.runtime", "libgua_runtime.so")]:
    rel = pathlib.Path(package) / "1.5.5/runtimes/linux-x64/native" / name
    library = next(pathlib.Path(root) / rel for root in packages if (pathlib.Path(root) / rel).is_file())
    shutil.copyfile(library, output / name)
pathlib.Path(os.environ["PLAYTEST_FIXTURE_DESCRIPTOR"]).write_text(json.dumps({
    "variant": "godot", "executable": str(editor), "project": str(project)
}))
PY
dotnet vstest "$test_dll" '--TestCaseFilter:FullyQualifiedName~LinuxCodexTests.OnlyRunnerCanDispatchToPlayer|FullyQualifiedName~LinuxCodexTests.LatePurchaseAfterCancellation' \
    --ResultsDirectory:"$stage" --logger:"trx;LogFileName=godot.trx"
python3 - "$stage/godot.trx" <<'PY'
import sys, xml.etree.ElementTree as ET
results = ET.parse(sys.argv[1]).findall(".//{*}UnitTestResult")
if len(results) != 2 or any(row.get("outcome") != "Passed" for row in results):
    sys.exit("Both isolated Codex and Godot tests must run and pass.")
PY
