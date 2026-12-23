from fnmatch import fnmatchcase
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]


def groups(configuration):
    pattern = re.compile(r'^      ([\w-]+):\n        patterns:\n((?:          - "[^"]+"\n)+)', re.MULTILINE)
    return {name: re.findall(r'"([^"]+)"', patterns) for name, patterns in pattern.findall(configuration)}


def actions_used(workflow):
    return set(re.findall(r"^\s*(?:-\s*)?uses:\s*([^@\s]+)@", workflow.read_text(), re.MULTILINE))


class DependabotTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        configuration = (ROOT / ".github/dependabot.yml").read_text()
        sections = re.split(r'^  - package-ecosystem: "([^"]+)"\n', configuration, flags=re.MULTILINE)
        cls.updates = dict(zip(sections[1::2], sections[2::2]))

    def test_nuget_covers_all_source_and_test_projects(self):
        nuget = self.updates["nuget"]
        directories = re.findall(r'^      - "(/[^"]+)"$', nuget, re.MULTILINE)
        projects = [project for directory in ("src", "tests") for project in (ROOT / directory).rglob("*.csproj")]
        self.assertTrue(projects)
        for project in projects:
            directory = "/" + project.parent.relative_to(ROOT).as_posix()
            self.assertTrue(any(fnmatchcase(directory, pattern) for pattern in directories), directory)
        self.assertIn('"Microsoft.WindowsAppSDK.*"', nuget)

    def test_windows_app_sdk_references_are_discoverable_without_store_properties(self):
        project = ET.parse(ROOT / "src/GHCPSpendTray.App/GHCPSpendTray.App.csproj")
        references = [
            (group, reference)
            for group in project.findall("ItemGroup")
            for reference in group.findall("PackageReference")
            if fnmatchcase(reference.get("Include", ""), "Microsoft.WindowsAppSDK.*")
        ]
        self.assertIn("Microsoft.WindowsAppSDK.Runtime", [
            reference.get("Include") for _, reference in references
        ])
        for group, reference in references:
            with self.subTest(package=reference.get("Include")):
                self.assertNotIn("Condition", group.attrib,
                                 "Dependabot must discover the whole SDK group without Store properties.")
                self.assertNotIn("Condition", reference.attrib,
                                 "Select deployment mode with WindowsAppSDKSelfContained, not package conditions.")

    def test_npm_covers_locked_artwork_tooling(self):
        npm = self.updates["npm"]
        self.assertIn('directory: "/tools"', npm)
        manifest = json.loads((ROOT / "tools/package.json").read_text())
        lock = json.loads((ROOT / "tools/package-lock.json").read_text())
        self.assertEqual(manifest["devDependencies"], lock["packages"][""]["devDependencies"])

    def test_sdk_ignores_major_minor_updates_and_actions_remain_grouped(self):
        sdk = self.updates["dotnet-sdk"]
        self.assertIn('directory: "/"', sdk)
        self.assertIn('"version-update:semver-major"', sdk)
        self.assertIn('"version-update:semver-minor"', sdk)
        actions = self.updates["github-actions"]
        self.assertIn('directory: "/"', actions)
        self.assertEqual(["*"], groups(actions)["actions"])

    def test_nuget_minimum_publish_age_is_enforced_and_matches_cooldown(self):
        source = ET.parse(ROOT / "nuget.config").find("packageSources/add[@key='nuget.org']")
        cooldown = re.search(r"^    cooldown:\n      default-days: (\d+)$", self.updates["nuget"], re.MULTILINE)
        self.assertIsNotNone(cooldown, "Dependabot must wait as long as nuget.config's minimum publish age.")
        self.assertEqual(int(source.get("minPublishAgeHours")), int(cooldown.group(1)) * 24)
        sdk_version = json.loads((ROOT / "global.json").read_text())["sdk"]["version"]
        sdk_version_parts = tuple(map(int, sdk_version.split(".")[:3]))
        self.assertGreaterEqual(
            sdk_version_parts,
            (11, 0, 100),
            "The pinned SDK must enforce nuget.config's minimum publish age.",
        )

    def test_auto_merge_skips_groups_that_dependabot_matches_first(self):
        workflow = (ROOT / ".github/workflows/dependabot-auto-merge.yml").read_text()
        skipped = re.findall(r"dependency-group != '([^']+)'", workflow)
        names = list(groups(self.updates["github-actions"]))
        self.assertTrue(skipped)
        for group in skipped:
            with self.subTest(group=group):
                self.assertIn(group, names)
                self.assertLess(names.index(group), names.index("actions"),
                                "Dependabot assigns a dependency to the first group it matches.")

    def test_actions_that_pr_checks_do_not_run_require_manual_review(self):
        workflows = ROOT / ".github/workflows"
        covered = actions_used(workflows / "verify.yml")
        manual = groups(self.updates["github-actions"])["actions-manual-review"]
        for workflow in workflows.glob("*.yml"):
            # The auto-merge workflow runs its own actions on every Dependabot PR.
            if workflow.name in ("verify.yml", "dependabot-auto-merge.yml"):
                continue
            for action in sorted(actions_used(workflow) - covered):
                with self.subTest(workflow=workflow.name, action=action):
                    self.assertTrue(any(fnmatchcase(action, pattern) for pattern in manual),
                                    "Add actions that PR checks do not run to actions-manual-review in dependabot.yml.")

    def test_all_updates_are_weekly_on_wednesday(self):
        for ecosystem, configuration in self.updates.items():
            with self.subTest(ecosystem=ecosystem):
                self.assertIn('interval: "weekly"', configuration)
                self.assertIn('day: "wednesday"', configuration)
                self.assertRegex(configuration, r"open-pull-requests-limit: [1-9]")

    def test_swift_updates_follow_package_manifests(self):
        manifests = [manifest for directory in ("src", "tests") for manifest in (ROOT / directory).rglob("Package.swift")]
        self.assertEqual("swift" in self.updates, bool(manifests),
                         "Configure Swift Dependabot updates when introducing Swift Package Manager dependencies.")


if __name__ == "__main__":
    unittest.main()
