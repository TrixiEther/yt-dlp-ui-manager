import unittest
from unittest.mock import mock_open, patch

from privacy import PRIVATE_FILE, decode, findings, github_test_merge


class PrivacyTests(unittest.TestCase):
    def test_only_exact_synthetic_pr_merge(self):
        event = '{"number":5,"pull_request":{"base":{"sha":"base"},"head":{"sha":"tip"}}}'
        env = dict(GITHUB_ACTIONS="true", GITHUB_EVENT_NAME="pull_request",
                   GITHUB_EVENT_PATH="event.json", GITHUB_SHA="merge", GITHUB_REF="refs/pull/5/merge")
        with patch.dict("os.environ", env), patch("builtins.open", mock_open(read_data=event)), \
                patch("privacy.git", return_value=b"merge base tip\n") as git:
            self.assertEqual(github_test_merge(), b"merge")
            for value in (b"merge base other", b"merge other tip", b"tip base", b"other base tip"):
                git.return_value = value
                self.assertIsNone(github_test_merge())
            git.return_value = b"merge base tip"
            for change in (dict(GITHUB_REF="refs/heads/master"), dict(GITHUB_EVENT_NAME="push"),
                           dict(GITHUB_ACTIONS="false")):
                with patch.dict("os.environ", change):
                    self.assertIsNone(github_test_merge())

    def test_findings(self):
        for example in [
            "D:" + r"\Videos\clip", "C:" + r"\\Users\\someone", "/home" + "/user/work",
            "contact" + "@example.org", "ghp_" + "a" * 36, "github_pat_" + "z" * 40,
            "Password = " + "'long-example'", "Bearer " + "X" * 24,
            "api_key: " + "a" * 24,
            "https://" + "name:password" + "@host/path", "-----BEGIN " + "PRIVATE KEY-----",
            "192.168." + "33.17", "S-1-5-21-" + "11-22-33-44"
        ]:
            with self.subTest(kind=example[:2]):
                self.assertTrue(list(findings("clean\n" + example)))
                self.assertEqual(next(findings(decode(example.encode("utf-16"))))[1], 1)

    def test_filenames(self):
        for name in [".env.local", "src/settings.json.bak", "catalog.db-wal", "data/cookies.txt", "proxy.dat",
                     "dev.pfx", ".work/checks/a.png", "channel/video.info.json"]:
            self.assertRegex(name, PRIVATE_FILE)
        self.assertNotRegex("src/Preferences.cs", PRIVATE_FILE)

    def test_safe_examples(self):
        self.assertFalse(list(findings("https://www.youtube.com/@NASA %LOCALAPPDATA%\\YtDlpManager")))
        self.assertFalse(list(findings("var label = token.ToString();")))


if __name__ == "__main__":
    unittest.main()
