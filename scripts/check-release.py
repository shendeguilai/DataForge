#!/usr/bin/env python3
"""Fail closed unless main's exact release has passed CI and its ACR mirror."""
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

WORKFLOWS = {"ci.yml": "CI", "publish-production-images.yml": "Publish production images"}


class GateError(ValueError):
    pass


def is_release_run(run, workflow, sha):
    path = ".github/workflows/" + workflow
    return (run.get("path") in (path, path + "@refs/heads/main") and run.get("head_sha") == sha
            and run.get("head_branch") == "main" and run.get("event") in ("push", "workflow_dispatch"))


def validate(runs, load_run, jobs, sha):
    for workflow, name in WORKFLOWS.items():
        matches = [run for run in runs if is_release_run(run, workflow, sha)]
        if not matches:
            raise GateError(name + " 暂未出现在指定提交的运行列表中，请稍后重试")
        latest = max(matches, key=lambda run: (run["run_number"], run.get("run_attempt", 1)))
        run = load_run(latest["id"])
        if (run.get("id") != latest["id"] or not is_release_run(run, workflow, sha)
                or run.get("run_attempt", 1) < latest.get("run_attempt", 1)):
            raise GateError(name + " 的运行状态尚未同步，请稍后重试")
        if run.get("status") != "completed" or run.get("conclusion") != "success":
            raise GateError(name + " 尚未成功，不允许部署")
        if workflow == "publish-production-images.yml":
            mirrors = [job for job in jobs(run["id"], run.get("run_attempt", 1)) if job.get("name") == "mirror-acr"]
            if not mirrors or any(job.get("run_id") != run["id"] or job.get("head_sha") != sha
                                  or job.get("status") != "completed" or job.get("conclusion") != "success" for job in mirrors):
                raise GateError("阿里云镜像同步尚未成功，不允许部署")


def get(path):
    request = urllib.request.Request("https://api.github.com/" + path,
                                     headers={"Accept": "application/vnd.github+json",
                                              "Cache-Control": "no-cache",
                                              "X-GitHub-Api-Version": "2022-11-28",
                                              "User-Agent": "DataForge-Deploy/1.0"})
    token = os.environ.get("GITHUB_TOKEN")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    for attempt in range(3):
        try:
            with urllib.request.urlopen(request, timeout=15) as response:
                data = response.read(4 * 1024 * 1024 + 1)
            if len(data) > 4 * 1024 * 1024:
                raise GateError("GitHub 返回过大")
            return json.loads(data)
        except (OSError, urllib.error.URLError) as error:
            if isinstance(error, urllib.error.HTTPError) and error.code not in (408, 429, 500, 502, 503, 504):
                raise
            if attempt == 2:
                raise
            time.sleep(1 << attempt)


def collect(path, key):
    result = []
    separator = "&" if "?" in path else "?"
    for page in range(1, 11):
        data = get(path + separator + "per_page=100&page=" + str(page))
        chunk = data[key]
        result.extend(chunk)
        if len(chunk) < 100 or len(result) >= data["total_count"]:
            return result
    raise GateError("GitHub 返回的结果过多，无法确认最新状态")


def main():
    sha = sys.argv[1] if len(sys.argv) == 2 else ""
    repo = os.environ.get("GITHUB_REPOSITORY", "shendeguilai/DataForge")
    if not re.fullmatch(r"[0-9a-f]{40}", sha) or not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repo):
        raise GateError("部署参数无效")
    prefix = "repos/" + repo
    if get(prefix + "/git/ref/heads/main")["object"]["sha"] != sha:
        raise GateError("main 已更新，请重新触发最新版本部署")
    actions = prefix + "/actions"
    # GitHub's repository and per-workflow indexes may become visible at different times.
    query = "?head_sha=" + sha
    runs = collect(actions + "/runs" + query, "workflow_runs")
    for workflow in WORKFLOWS:
        runs.extend(collect(actions + "/workflows/" + workflow + "/runs" + query, "workflow_runs"))

    def load_run(run_id):
        return get(actions + "/runs/" + str(run_id))

    def jobs(run_id, attempt):
        return collect(actions + "/runs/" + str(run_id) + "/attempts/" + str(attempt) + "/jobs", "jobs")

    validate(runs, load_run, jobs, sha)
    print("版本检查通过：" + sha)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Do not print HTTP request headers, response bodies or tokens.
        print("发布检查未通过：" + (str(error) if isinstance(error, GateError)
                                  else "无法读取 GitHub 状态，请稍后重试"), file=sys.stderr)
        sys.exit(1)
