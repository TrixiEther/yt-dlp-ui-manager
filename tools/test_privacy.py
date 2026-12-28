import unittest

from privacy import PRIVATE_FILE, decode, findings


class PrivacyTests(unittest.TestCase):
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
