import importlib.util
import io
import json
import pathlib
import subprocess
import tempfile
import unittest
import urllib.error
from unittest.mock import patch

ROOT = pathlib.Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("release", ROOT / "scripts/check-release.py")
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)
SHA = "a" * 40


class ReleaseGateTests(unittest.TestCase):
    def runs(self):
        return [dict(name=name, path=f".github/workflows/{workflow}", head_sha=SHA, head_branch="main", event="push",
                     status="completed", conclusion="success", id=i, run_number=1)
                for i, (workflow, name) in enumerate(release.WORKFLOWS.items())]

    @staticmethod
    def mirror(run_id, conclusion="success"):
        return [dict(name="mirror-acr", run_id=run_id, head_sha=SHA, status="completed", conclusion=conclusion)]

    def validate(self, runs, mirror="success"):
        release.validate(runs, {run["id"]: run for run in runs}.__getitem__,
                         lambda run_id, attempt: self.mirror(run_id, mirror), SHA)

    def test_requires_matching_successful_checks_and_actual_acr_mirror(self):
        self.validate(self.runs())
        for change in ({"conclusion": "failure"}, {"status": "in_progress"},
                       {"head_sha": "b" * 40}, {"head_branch": "feature"}, {"path": ".github/workflows/lookalike.yml"}):
            runs = self.runs()
            runs[0].update(change)
            with self.assertRaises(ValueError):
                self.validate(runs)
        with self.assertRaises(ValueError):
            self.validate(self.runs(), "skipped")

    def test_newer_failed_rerun_does_not_use_old_success(self):
        runs = self.runs()
        runs.append(dict(runs[0], run_attempt=2, conclusion="failure"))
        with self.assertRaises(ValueError):
            self.validate(runs)

    def test_indexes_missing_ci_and_renamed_display_use_exact_workflow_paths(self):
        ci, publish = self.runs()
        ci["name"] = "Unrelated localized display label"
        current = dict(publish, run_attempt=2)
        paths = []

        def response(path):
            paths.append(path)
            if path.endswith("/git/ref/heads/main"):
                return {"object": {"sha": SHA}}
            if "/attempts/2/jobs?" in path:
                return {"total_count": 1, "jobs": self.mirror(current["id"])}
            if "/actions/runs?" in path:
                return {"total_count": 2, "workflow_runs": [ci, current]}
            if "/actions/workflows/" in path:
                return {"total_count": 0, "workflow_runs": []}
            return {str(run["id"]): run for run in (ci, current)}[path.rsplit("/", 1)[-1]]

        with patch.object(release, "get", response), patch.object(release.sys, "argv", ["check-release.py", SHA]):
            release.main()
        self.assertTrue(any(f"head_sha={SHA}" in path for path in paths))
        self.assertTrue(any("/attempts/2/jobs?" in path for path in paths))

    def test_transient_github_reads_retry_but_permission_errors_do_not(self):
        request = "repos/example/repository/actions/runs"
        unavailable = urllib.error.URLError("fixture network interruption")
        response = io.BytesIO(json.dumps({"workflow_runs": []}).encode())
        with patch.object(release.urllib.request, "urlopen", side_effect=[unavailable, response]) as call, \
                patch.object(release.time, "sleep"):
            self.assertEqual(release.get(request), {"workflow_runs": []})
        self.assertEqual(call.call_count, 2)
        forbidden = urllib.error.HTTPError("https://example.invalid", 403, "forbidden", {}, None)
        with patch.object(release.urllib.request, "urlopen", side_effect=forbidden) as call, \
                self.assertRaises(urllib.error.HTTPError):
            release.get(request)
        self.assertEqual(call.call_count, 1)


class DeploymentScriptTests(unittest.TestCase):
    def shell(self, commands):
        return subprocess.run(["bash", "-c", 'source "$1"; ' + commands, "test", str(ROOT / "scripts/prod.sh")],
                              capture_output=True, text=True, timeout=10)

    def test_service_detection_consumes_all_output_and_pulls_both_generation_images(self):
        result = self.shell("""
            compose() { printf 'generation-runner\n'; for ((i=0;i<10000;i++)); do printf 'service-%s\n' "$i"; done; }
            uses_registry_images() { return 0; }
            compose_tagged() { printf '%s\n' "$*"; }
            CSP_SIM_ENABLED=true
            prepare_release_images testsha
        """)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("generation-runner generation-sandbox-image", result.stdout)
        self.assertIn("csp-judge-worker csp-sandbox-image", result.stdout)

    def test_invalid_compose_fails_before_pull(self):
        result = self.shell("""
            compose() { return 1; }
            compose_tagged() { echo UNEXPECTED_PULL; }
            CSP_SIM_ENABLED=false
            prepare_release_images testsha
        """)
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn("UNEXPECTED_PULL", result.stdout)

    def test_failed_database_dump_never_claims_backup_success(self):
        with tempfile.TemporaryDirectory(prefix="dataforge-backup-test-") as directory:
            result = self.shell("""
                DATAFORGE_BACKUP_DIR=$2
                POSTGRES_PASSWORD=test POSTGRES_USER=test POSTGRES_DB=test
                compose() { return 1; }
                backup_database test || exit 8
            """.replace("$2", "'" + directory + "'"))
            self.assertEqual(result.returncode, 8)
            self.assertNotIn("备份完成", result.stdout)
            self.assertFalse((pathlib.Path(directory) / "test/SHA256SUMS").exists())

    def test_backup_failure_restores_website_and_existing_judge(self):
        result = self.shell("""
            require_command() { :; }
            git() { case "$*" in *rev-parse*) printf '%040d\n' 1;; esac; }
            current_deployed_commit() { printf '%040d\n' 2; }
            running_gateway_host() { :; }
            ensure_execution_secret() { :; }
            prepare_release_images() { :; }
            start_database() { :; }
            wait_for_database() { :; }
            stop_optional_judge() { :; }
            backup_before_deploy() { return 1; }
            uses_registry_images() { return 0; }
            compose_tagged() { echo "tagged $*"; }
            compose() { echo "compose $*"; }
            wait_for_application() { :; }
            start_tagged_service() { echo UNEXPECTED_START; }
            CSP_SIM_ENABLED=true
            deploy
        """)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("--no-deps app", result.stdout)
        self.assertIn("start csp-studio generation-runner", result.stdout)
        self.assertIn("start csp-judge-worker", result.stdout)
        self.assertNotIn("UNEXPECTED_START", result.stdout)

    def test_gateway_discovery_uses_hardened_metadata_without_echoing_the_token(self):
        result = self.shell("""
            ip() { :; }
            curl() {
                case "$*" in
                  *'latest/api/token') printf 'ephemeral-token';;
                  *'latest/meta-data/eipv4')
                    [[ "$*" == *'--header @-'* && "$*" != *'ephemeral-token'* ]] || return 1
                    read -r header
                    [[ "$header" == 'X-aliyun-ecs-metadata-token: ephemeral-token' ]] || return 1
                    printf '8.148.185.99';;
                  *) return 1;;
                esac
            }
            PUBLIC_PORT=8080
            configure_gateway pinned ''
            printf 'selected=%s\n' "$DATAFORGE_GATEWAY_HOST"
        """)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("selected=8.148.185.99", result.stdout)
        self.assertNotIn("ephemeral-token", result.stdout + result.stderr)

    def test_unknown_instance_refuses_to_report_a_managed_release(self):
        result = self.shell("""
            detect_classroom_gateway() { return 1; }
            configure_gateway pinned ''
            echo UNEXPECTED_CONTINUATION
        """)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("无法确认本机公网地址", result.stderr)
        self.assertNotIn("UNEXPECTED_CONTINUATION", result.stdout)

    def test_gateway_preflight_rejects_unsupported_compose_and_unexpected_port_443_listener(self):
        for mocked, error in (("compose() { return 1; }", "!reset"),
                              ("compose() { :; }; ss() { echo listening; }", "已有服务监听 443")):
            result = self.shell("DATAFORGE_GATEWAY_HOST=8.148.185.99; " + mocked + "; check_gateway_configuration ''")
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(error, result.stderr)

    def test_failed_https_first_launch_releases_8080_and_restarts_base_image(self):
        result = self.shell("""
            require_command() { :; }
            git() { case "$*" in *rev-parse*) printf '%040d\\n' 1;; esac; }
            current_deployed_commit() { printf '%040d\\n' 2; }
            running_gateway_host() { :; }
            check_gateway_configuration() { :; }
            ensure_execution_secret() { :; }
            prepare_release_images() { :; }
            prepare_gateway() { :; }
            start_database() { :; }
            wait_for_database() { :; }
            stop_optional_judge() { :; }
            backup_before_deploy() { echo BACKUP_OK; }
            uses_registry_images() { return 1; }
            compose_tagged() { echo "gateway=${DATAFORGE_GATEWAY_HOST:-} tagged $*"; }
            compose() { :; }
            wait_for_application() { :; }
            wait_for_csp_studio() { :; }
            wait_for_gateway() { [[ -z "${DATAFORGE_GATEWAY_HOST:-}" ]]; }
            stop_gateway() { echo RELEASE_8080; }
            PUBLIC_PORT=8080 CSP_SIM_ENABLED=false DATAFORGE_MANAGED_HTTPS_HOST=8.148.185.99
            deploy
        """)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("gateway=8.148.185.99 tagged", result.stdout)
        self.assertIn("gateway= tagged 0000000000000000000000000000000000000002 up", result.stdout)
        self.assertLess(result.stdout.index("BACKUP_OK"), result.stdout.index("RELEASE_8080"))
        self.assertLess(result.stdout.index("RELEASE_8080"), result.stdout.rindex("--no-deps app"))

    def test_first_https_deploy_can_reuse_the_current_sha_and_records_only_after_health(self):
        result = self.shell("""
            require_command() { :; }
            git() { case "$*" in *rev-parse*) printf '%040d\\n' 1;; esac; }
            current_deployed_commit() { printf '%040d\\n' 1; }
            running_gateway_host() { :; }
            detect_classroom_gateway() { printf '8.148.185.99'; }
            check_gateway_configuration() { :; }
            ensure_execution_secret() { :; }
            prepare_release_images() { :; }
            prepare_gateway() { echo GATEWAY_IMAGE_OK; }
            start_database() { :; }
            wait_for_database() { :; }
            stop_optional_judge() { :; }
            backup_before_deploy() { echo BACKUP_OK; }
            uses_registry_images() { return 0; }
            compose_tagged() { echo "tagged $*"; }
            compose() { :; }
            wait_for_application() { :; }
            wait_for_csp_studio() { :; }
            wait_for_gateway() { [[ ! -s "$STATE_FILE" ]] && echo HTTPS_OK; }
            cleanup_old_backups() { :; }
            PUBLIC_PORT=8080 CSP_SIM_ENABLED=false
            STATE_FILE=$(mktemp)
            trap 'rm -f "$STATE_FILE"' EXIT
            deploy 0000000000000000000000000000000000000001
            cat "$STATE_FILE"
        """)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertLess(result.stdout.index("GATEWAY_IMAGE_OK"), result.stdout.index("BACKUP_OK"))
        self.assertLess(result.stdout.index("BACKUP_OK"), result.stdout.index("--no-deps gateway"))
        self.assertLess(result.stdout.index("HTTPS_OK"), result.stdout.index("部署成功"))
        self.assertTrue(result.stdout.endswith("0000000000000000000000000000000000000001\n"))

    def test_restore_pre_gateway_revision_stops_gateway_and_uses_direct_app(self):
        with tempfile.TemporaryDirectory(prefix="dataforge-restore-test-") as directory:
            workspace = pathlib.Path(directory)
            backup = workspace / "backup"
            backup.mkdir()
            (backup / "manifest.env").write_text(f"git_commit={SHA}\n", encoding="utf-8")
            (backup / "database.dump").touch()
            (workspace / "runtime").mkdir()
            result = self.shell(f"DATAFORGE_BACKUP_DIR='{workspace.as_posix()}'; " + """
                DATAFORGE_RUNTIME_DIR_HOST="$DATAFORGE_BACKUP_DIR/runtime"
                STATE_FILE="$DATAFORGE_BACKUP_DIR/commit"
                POSTGRES_DB=fixture POSTGRES_USER=fixture POSTGRES_PASSWORD=fixture
                running_gateway_host() { printf '8.148.185.99'; }
                git() { case "$*" in *cat-file*) return 1;; *switch*) echo CHECKED_OUT_OLD;; esac; }
                sha256sum() { :; }
                uses_registry_images() { return 0; }
                cache_registry_images_with_local_tags() { echo IMAGE_CACHED; }
                stop_gateway() { echo RELEASE_8080; }
                start_database() { :; }
                wait_for_database() { :; }
                stop_optional_judge() { :; }
                compose() { if [[ "$*" == *pg_restore* ]]; then echo DATABASE_RESTORED; fi; }
                compose_has_service() { return 1; }
                compose_has_csp_studio() { return 1; }
                start_tagged_service() { echo "gateway=${DATAFORGE_GATEWAY_HOST:-} start $*"; }
                wait_for_application() { :; }
                tar() { :; }
                chown() { :; }
                CSP_SIM_ENABLED=false
                restore_backup backup --confirm
            """)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertLess(result.stdout.index("RELEASE_8080"), result.stdout.index("DATABASE_RESTORED"))
        self.assertIn(f"gateway= start {SHA} app", result.stdout)
        self.assertIn("恢复完成", result.stdout)

    def test_pinned_release_rejects_mismatched_checkout(self):
        result = self.shell("""
            require_command() { :; }
            git() { case "$*" in *rev-parse*) printf '%040d\n' 1;; *pull*) echo UNEXPECTED_PULL;; esac; }
            current_deployed_commit() { printf '%040d\n' 2; }
            deploy aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        """)
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn("UNEXPECTED_PULL", result.stdout)

    def test_forced_ssh_entry_rejects_shell_and_injection(self):
        for command in ("", "bash", "deploy main", "deploy " + SHA + "; id", "deploy " + SHA + "\nwhoami"):
            result = subprocess.run(["bash", str(ROOT / "deploy/ssh-entry.sh")],
                                    env={"SSH_ORIGINAL_COMMAND": command}, capture_output=True, timeout=5)
            self.assertEqual(result.returncode, 64, command)


if __name__ == "__main__":
    unittest.main()
