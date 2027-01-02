"""Offline checks using a real package-smoke stage and a fake GitHub API."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import prepare_release as release
import submit_winget as winget


TAG = "gua-playtest-v1.2.3"


class ReleaseTests(unittest.TestCase):
    def test_stable(self):
        self.assertEqual(release.stable_version(TAG), "1.2.3")
        for bad in ("v1.2.3", "gua-qa-v1.2.3", "1.2.3", "gua-playtest-v01.2.3", TAG + "-dev", TAG + "/other"):
            with self.assertRaises(ValueError):
                release.stable_version(bad)

    def test_stage(self):
        evidence = json.loads((stage / "evidence.json").read_text(encoding="utf-8"))
        version = next(c["version"] for c in evidence["checks"] if c.get("operation") == "distribution")
        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / "dist"
            with self.assertRaisesRegex(ValueError, "commit or RID"):
                release.prepare(stage, version, "wrong", output)
            with self.assertRaisesRegex(ValueError, "tool verification"):
                release.prepare(stage, "wrong", head, output)
            with patch.object(release, "digest", return_value="bad"):
                with self.assertRaisesRegex(ValueError, "Checksum mismatch for Gua.Playtest.Cli"):
                    release.prepare(stage, version, head, output)
            release.prepare(stage, version, head, output)
            self.assertEqual(sorted(p.name for p in output.iterdir()),
                             [f"Gua.Playtest.Cli.{version}.nupkg", "SHA256SUMS", "gua-playtest-win-x64.zip"])

    def test_submit(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(winget, "api") as api:
            folder = Path(tmp) / "manifests/g/Gua/Playtest/1.2.3"
            folder.mkdir(parents=True)
            for suffix in ("", ".installer", ".locale.en-US"):
                (folder / f"Gua.Playtest{suffix}.yaml").write_text("fixture")
            api.side_effect = [[], {"parent": {"full_name": "microsoft/winget-pkgs"}}, [],
                               {"sha": "parent", "commit": {"tree": {"sha": "base"}}}, {},
                               {"sha": "tree"}, {"sha": "commit"}, {}, {"html_url": "new"}]
            self.assertEqual(winget.submit(TAG, Path(tmp)), "new")
            self.assertEqual(len(api.call_args_list[5].args[1]["tree"]), 3)
            self.assertEqual(api.call_args.args[0], "repos/microsoft/winget-pkgs/pulls")
            self.assertEqual(api.call_args.args[1]["head"], "gua-project:gua-playtest-1.2.3")
            self.assertTrue(api.call_args.args[1]["body"].endswith("/releases/tag/" + TAG))
            pr = {"state": "open", "html_url": "existing", "head": {"sha": "commit"}}
            branch = [{"ref": "refs/heads/gua-playtest-1.2.3", "object": {"sha": "commit"}}]
            fork = {"parent": {"full_name": "microsoft/winget-pkgs"}}
            base = {"sha": "parent", "commit": {"tree": {"sha": "base"}}}
            commit = {"parents": [{"sha": "parent"}], "commit": {"tree": {"sha": "tree"}}}
            comparison = {"merge_base_commit": {"sha": "parent"}}
            with self.subTest("stale installer hash on an open PR"):
                api.reset_mock()
                api.side_effect = [[pr], fork, branch, commit, comparison, base, {"sha": "different"}]
                with self.assertRaisesRegex(ValueError, "branch differs"):
                    winget.submit(TAG, Path(tmp))
                self.assertFalse(any(c.args[0].endswith("/pulls") for c in api.call_args_list))
            with self.subTest("unrelated predecessor before the three manifests"):
                api.reset_mock()
                api.side_effect = [[], fork, branch, commit, {**base, "merge_base_commit": {"sha": "earlier"}},
                                   {"sha": "tree"}, {"html_url": "unwanted"}]
                with self.assertRaisesRegex(ValueError, "unrelated"):
                    winget.submit(TAG, Path(tmp))
                self.assertFalse(any(c.args[0].endswith("/pulls") for c in api.call_args_list))
            api.side_effect = [[pr], fork, branch, commit, comparison, base, {"sha": "tree"}]
            self.assertEqual(winget.submit(TAG, Path(tmp)), "existing")
            merged = {**pr, "state": "closed", "merged_at": "today"}
            api.side_effect = [[merged], fork] + [{"content": "Zml4dHVyZQ=="}] * 3
            self.assertEqual(winget.submit(TAG, Path(tmp)), "existing")
            api.side_effect = [[merged], fork, {"content": "YmFk"}]
            with self.assertRaisesRegex(ValueError, "Merged manifests differ"):
                winget.submit(TAG, Path(tmp))
            api.side_effect = [[{"state": "closed", "merged_at": None}]]
            with self.assertRaisesRegex(ValueError, "closed"):
                winget.submit(TAG, Path(tmp))


if __name__ == "__main__":
    stage, head = Path(sys.argv[1]), sys.argv[2]
    unittest.main(argv=sys.argv[:1])
