"""Submit the validated manifests through the same organization fork as Gua QA."""
import base64
import json
from pathlib import Path
import subprocess
import sys

from prepare_release import stable_version

FORK = "repos/gua-project/winget-pkgs"
UPSTREAM = "repos/microsoft/winget-pkgs"


def api(path, data=None):
    args = ["gh", "api", path]
    if data is not None:
        args += ["--method", "POST", "--input", "-"]
    result = subprocess.run(args, check=True, capture_output=True, text=True, encoding="utf-8",
                            input=json.dumps(data) if data is not None else None)
    return json.loads(result.stdout)


def submit(tag, root):
    version = stable_version(tag)
    branch = f"gua-playtest-{version}"
    head = f"gua-project:{branch}"
    prs = api(f"{UPSTREAM}/pulls?state=all&head={head}&base=master")
    if prs:
        if prs[0]["state"] == "closed" and not prs[0]["merged_at"]:
            raise ValueError("Previous WinGet submission closed without merge")


    if api(FORK)["parent"]["full_name"].lower() != "microsoft/winget-pkgs":
        raise ValueError("Unexpected fork parent")
    folder = f"manifests/g/Gua/Playtest/{version}"
    files = [f"{folder}/Gua.Playtest{suffix}.yaml" for suffix in ("", ".installer", ".locale.en-US")]
    entries = [{"path": name, "mode": "100644", "type": "blob",
                "content": (root / name).read_bytes().decode("utf-8")} for name in files]
    if prs and prs[0]["state"] == "closed":
        for item in entries:
            remote = api(f"{UPSTREAM}/contents/{item['path']}?ref=master")
            if base64.b64decode(remote["content"]) != item["content"].encode():
                raise ValueError("Merged manifests differ")
        return prs[0]["html_url"]
    ref = f"refs/heads/{branch}"
    existing = [r for r in api(f"{FORK}/git/matching-refs/heads/{branch}") if r["ref"] == ref]
    if prs and (not existing or existing[0]["object"]["sha"] != prs[0]["head"]["sha"]):
        raise ValueError("Unexpected PR head")
    if existing:
        # Recover only our exact tree after a partial submission. Never force-push.
        sha = existing[0]["object"]["sha"]
        commit = api(f"{FORK}/commits/{sha}")
        parent, = commit["parents"]
        comparison = api(f"{UPSTREAM}/compare/master...{sha}")
        if comparison["merge_base_commit"]["sha"] != parent["sha"]:
            raise ValueError("Submission includes unrelated history")
        base = api(f"{FORK}/commits/{parent['sha']}")
    else:
        base = api(f"{UPSTREAM}/commits/master")
        # A fork may lag upstream. Require the parent commit to be accessible.
        api(f"{FORK}/commits/{base['sha']}")
    tree = api(f"{FORK}/git/trees", {"base_tree": base["commit"]["tree"]["sha"], "tree": entries})
    title = f"New version: Gua.Playtest version {version}"
    if existing:
        if tree["sha"] != commit["commit"]["tree"]["sha"]:
            raise ValueError("Existing submission branch differs")
        if prs:
            return prs[0]["html_url"]
    else:
        commit = api(f"{FORK}/git/commits", {"message": title, "tree": tree["sha"], "parents": [base["sha"]]})
        api(f"{FORK}/git/refs", {"ref": ref, "sha": commit["sha"]})
    return api(f"{UPSTREAM}/pulls", {
        "head": head, "base": "master", "title": title,
        "body": f"https://github.com/gua-project/gua-playtest/releases/tag/{tag}",
    })["html_url"]


if __name__ == "__main__":
    print(submit(sys.argv[1], Path("winget")))
