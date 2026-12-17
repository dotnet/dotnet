---
name: "Build Failure Analysis"
description: >-
  When the Azure Pipelines PR build (`arcade-pr`) fails, downloads the binary
  logs that build already produced — it does NOT rebuild — and delegates to
  the `build-failure-analyst` agent, which queries the binlogs live via the
  containerized `binlog-mcp` MCP server to identify root causes, post a PR
  comment summarizing them, and attach inline `suggestion` blocks tied to the
  diff.

# This workflow is **advisory**, not gating, and it performs **no build of its
# own**. Arcade's authoritative PR build runs on Azure DevOps
# (dnceng-public/public, pipeline "arcade-pr", definitionId 283) and publishes
# each build leg's binary log as a `Logs_Build_<leg>` pipeline artifact. When
# that build's GitHub check reports failure, this workflow downloads the
# binlogs from **all** build legs (anonymously — dnceng-public/public is a
# public project) and the agent analyses whichever leg(s) actually contain
# errors. Reusing the binlogs avoids a duplicate build: the analysis pipeline
# only downloads build artifacts (data) and reads them — it does **not** build
# or execute PR code. (gh-aw's generated agent job **does** check out the
# repository — via `actions/checkout` — to load the workflow's own agent
# configuration; that checkout is for tooling only and uses the event's ref,
# **not** the PR head, so no PR code is built or executed.)

on:
  # `check_run` fires for every check on a commit, so the `fetch-binlog` job
  # below filters tightly to the `arcade-pr` build check reporting failure.
  check_run:
    types: [completed]
  # Advisory analysis should run for **every** failing PR — including external
  # contributors' PRs, which are the most likely to break the build. Disable
  # gh-aw's default author-association gate (which would otherwise skip
  # non-write-access actors, and on `check_run` the actor is the pipeline app
  # anyway). This is safe here: the workflow only reads a public binlog and
  # posts advisory comments — it never builds or executes PR code.
  roles: all
  # Manual entry point for reruns / testing: analyse a specific Azure DevOps
  # build id and post to a specific PR.
  workflow_dispatch:
    inputs:
      ado-build-id:
        description: "Azure DevOps build id to analyze (dnceng-public/public)."
        required: true
        type: string
      pr-number:
        description: "PR number to post the analysis on."
        required: true
        type: string
  # Gate the whole AI pipeline on the fetch job so the agent only runs when a
  # binlog was actually retrieved.
  needs: [fetch-binlog]

# Activate (and run the agent) only when the fetch job retrieved at least one
# binlog. When `check_run` fires for an unrelated / passing check the
# fetch-binlog job is skipped, its output is empty, and this cascades into a
# skipped agent — no AI calls on anything but a real `arcade-pr` failure whose
# PR targets an in-scope base branch.
if: needs.fetch-binlog.outputs.binlog-found == 'true'

# Least-privilege for the workflow/agent jobs. The agent runs read-only; it
# does NOT post directly. All PR writes (summary comment + inline review
# suggestions) go through gh-aw **safe-outputs**, which the compiler emits as
# a separate `safe_outputs` job granted `pull-requests: write` + `issues:
# write` in the generated lock. Keep `pull-requests: read` here so the AI
# agent job stays least-privilege — do NOT raise it to `write`, that would
# hand PR-write scope to the agent job unnecessarily.
#
# Do NOT add `copilot-requests: write` here. The ephemeral Actions token
# previously failed inference with HTTP 403 in this org (see #17301).
# Copilot authentication comes from the PAT pool in the shared import, using
# the protected copilot-pat-pool environment, not the legacy repository token.
permissions:
  contents: read
  pull-requests: read

# Must match the selector's environment in the shared authentication import.
environment: copilot-pat-pool

concurrency:
  # Only real `arcade-pr` check_run events (and manual dispatch for a PR) use a
  # PR/head-scoped group, so a newer analysis supersedes an in-progress one for
  # the same PR. Every OTHER completed check_run on the PR would otherwise land
  # in the same group and — with cancel-in-progress — abort the running real
  # analysis, so those get a unique per-run group that collides with nothing.
  group: ${{ (github.event_name == 'check_run' && github.event.check_run.name == 'arcade-pr' && format('build-failure-analysis-{0}', github.event.check_run.pull_requests[0].number || github.event.check_run.head_sha)) || (github.event_name == 'workflow_dispatch' && format('build-failure-analysis-{0}', inputs['pr-number'])) || format('build-failure-analysis-run-{0}', github.run_id) }}
  cancel-in-progress: true

timeout-minutes: 30

# Include the OpenAI apply_patch replay-ID fix for the default model.
sandbox:
  agent:
    id: awf
    version: "v0.29.11"

network:
  allowed:
    - defaults
    - dotnet

imports:
  - shared/build-failure-analysis-shared.md

# Live binlog access for the agent. The build-leg binlogs are downloaded from
# Azure DevOps by the fetch-binlog job into a directory, uploaded as an
# artifact, downloaded by the agent job to `/tmp/binlogs`, and mounted
# read-only into this container at `/data/binlogs` by the gh-aw MCP gateway.
#
# This binlog container remains tag-based in the generated lock. The
# authentication migration leaves the image and its read-only mount unchanged.
# Refresh/inspect the current digest with:
#   docker buildx imagetools inspect \
#     mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-binlog-mcp-amd64
mcp-servers:
  binlog-mcp:
    container: "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-binlog-mcp-amd64"
    mounts:
      - "/tmp/binlogs:/data/binlogs:ro"
    allowed: ["*"]

# Custom job that reuses the binlogs from the failed Azure DevOps build instead
# of rebuilding. It resolves the ADO build id (from the check details URL or
# the dispatch input), verifies the PR targets an in-scope base branch,
# downloads every `Logs_Build_*` artifact, extracts each leg's `*.binlog`, and
# uploads them for the agent job.
jobs:
  fetch-binlog:
    name: Fetch binlogs (Azure Pipelines)
    runs-on: ubuntu-latest
    timeout-minutes: 15
    # `check_run` fires for every check; only act on the arcade PR build check
    # reporting failure (or a manual dispatch).
    if: >
      github.event_name == 'workflow_dispatch' ||
      (github.event.check_run.name == 'arcade-pr' && github.event.check_run.conclusion == 'failure')
    permissions:
      contents: read
      pull-requests: read
    outputs:
      binlog-found: ${{ steps.fetch.outputs.binlog-found }}
      pr-number: ${{ steps.fetch.outputs.pr-number }}
      pr-head-sha: ${{ steps.fetch.outputs.pr-head-sha }}
      pr-merge-sha: ${{ steps.fetch.outputs.pr-merge-sha }}
      ado-build-id: ${{ steps.fetch.outputs.ado-build-id }}
      ado-build-url: ${{ steps.fetch.outputs.ado-build-url }}
    steps:
      - name: Download binlogs from the failed Azure Pipelines build
        id: fetch
        shell: bash
        env:
          GH_TOKEN: ${{ github.token }}
          GH_AW_REPO: ${{ github.repository }}
          ADO_API: "https://dev.azure.com/dnceng-public/public/_apis"
          ADO_BUILD_UI: "https://dev.azure.com/dnceng-public/public/_build/results"
          # arcade-pr pipeline definition id in dnceng-public/public (used to
          # validate a dispatched build id belongs to the right pipeline).
          ADO_BUILD_DEFINITION_ID: "283"
          EVENT_NAME: ${{ github.event_name }}
          CHECK_DETAILS_URL: ${{ github.event.check_run.details_url }}
          CHECK_HEAD_SHA: ${{ github.event.check_run.head_sha }}
          CHECK_PR_NUMBER: ${{ github.event.check_run.pull_requests[0].number }}
          DISPATCH_BUILD_ID: ${{ inputs['ado-build-id'] }}
          DISPATCH_PR_NUMBER: ${{ inputs['pr-number'] }}
        run: |
          # Advisory + best-effort: on any gap emit binlog-found=false and the
          # agent pipeline stays inert.
          set +e
          set +o pipefail
          emit_none() { echo "binlog-found=false" >> "$GITHUB_OUTPUT"; exit 0; }

          # --- 1. Resolve the Azure DevOps build id ---
          if [ "${EVENT_NAME}" = "workflow_dispatch" ]; then
            BUILD_ID="${DISPATCH_BUILD_ID}"
          else
            # details_url looks like: .../_build/results?buildId=NNN&view=...
            BUILD_ID=$(printf '%s' "${CHECK_DETAILS_URL}" | grep -oE 'buildId=[0-9]+' | head -1 | cut -d= -f2)
          fi
          echo "Azure DevOps build id: '${BUILD_ID}'"
          [ -z "${BUILD_ID}" ] && { echo "::warning::Could not resolve an ADO build id."; emit_none; }
          # The build id feeds directly into ADO API URLs below; require it to
          # be purely numeric (esp. on workflow_dispatch, where it is free-form
          # input) so a malformed value can't alter the request path/query.
          if ! printf '%s' "${BUILD_ID}" | grep -qE '^[0-9]+$'; then
            echo "::warning::Resolved ADO build id '${BUILD_ID}' is not numeric; refusing."; emit_none
          fi

          # Fetch the build metadata once, up front: it is the authoritative
          # source both for the PR number (via sourceBranch) and for the
          # definition/result/revision validated in step 4.
          build_json=$(curl -sSL --retry 3 "${ADO_API}/build/builds/${BUILD_ID}?api-version=7.1")
          RESULT=$(printf '%s' "${build_json}" | jq -r '.result // empty')
          DEF_ID=$(printf '%s' "${build_json}" | jq -r '.definition.id // empty')
          SRC_BRANCH=$(printf '%s' "${build_json}" | jq -r '.sourceBranch // empty')
          # A PR build's sourceBranch is exactly `refs/pull/<n>/merge`, so it
          # identifies the PR unambiguously — unlike the commit->PRs API, which
          # can return several PRs in an unspecified order.
          BUILD_PR_NUM=$(printf '%s' "${SRC_BRANCH}" | sed -n 's#^refs/pull/\([0-9]\{1,\}\)/merge$#\1#p')

          # --- 2. Resolve the PR number + head SHA ---
          if [ "${EVENT_NAME}" = "workflow_dispatch" ]; then
            PR_NUMBER="${DISPATCH_PR_NUMBER}"
            HEAD_SHA=""
          else
            # Prefer the PR named by the build's own sourceBranch (authoritative:
            # `refs/pull/<n>/merge`) over check_run.pull_requests[0], whose order
            # isn't guaranteed and can name a different PR that shares the commit.
            PR_NUMBER="${BUILD_PR_NUM:-${CHECK_PR_NUMBER}}"
            HEAD_SHA="${CHECK_HEAD_SHA}"
          fi
          [ -z "${PR_NUMBER}" ] && { echo "::warning::Could not resolve a PR number."; emit_none; }
          # PR_NUMBER feeds `gh api .../pulls/<n>` and the `refs/pull/<n>/merge`
          # comparison; require it numeric so a malformed value can't reach the
          # GitHub API path (traversal-like input) or skew the branch match.
          if ! printf '%s' "${PR_NUMBER}" | grep -qE '^[0-9]+$'; then
            echo "::warning::Resolved PR number '${PR_NUMBER}' is not numeric; refusing."; emit_none
          fi

          # --- 3. Scope check: only analyse PRs targeting main / release/* ---
          PR_JSON=$(gh api "repos/${GH_AW_REPO}/pulls/${PR_NUMBER}" 2>/dev/null)
          BASE_REF=$(printf '%s' "${PR_JSON}" | jq -r '.base.ref // empty')
          # An empty BASE_REF means the `gh api` call failed or returned no
          # data (rate limit / transient error), NOT that the PR targets an
          # out-of-scope branch. Treat it as a data-resolution failure so a
          # valid PR isn't silently skipped and misreported as base '' out of
          # scope.
          [ -z "${BASE_REF}" ] && { echo "::warning::Could not resolve the base ref for PR #${PR_NUMBER} (GitHub API returned no data); treating as a data-resolution failure, not an out-of-scope branch."; emit_none; }
          [ -z "${HEAD_SHA}" ] && HEAD_SHA=$(printf '%s' "${PR_JSON}" | jq -r '.head.sha // empty')
          case "${BASE_REF}" in
            main|release/*) echo "PR #${PR_NUMBER} base '${BASE_REF}' is in scope." ;;
            *) echo "::warning::PR #${PR_NUMBER} base '${BASE_REF}' is out of scope (main, release/*); skipping."; emit_none ;;
          esac

          # --- 4. Validate the build for EVERY trigger (not just dispatch):
          #        it must be the arcade-pr definition (283), have failed, and
          #        belong to this PR (sourceBranch == refs/pull/<PR>/merge).
          #        For `check_run` the build id is parsed from a check payload
          #        we don't fully trust; for dispatch the build id and PR
          #        number are independent inputs. Validating on both paths
          #        prevents downloading an unrelated build or posting its
          #        analysis to the wrong PR.
          echo "ADO build ${BUILD_ID}: result='${RESULT}' definition='${DEF_ID}' sourceBranch='${SRC_BRANCH}'"
          if [ "${DEF_ID}" != "${ADO_BUILD_DEFINITION_ID}" ]; then
            echo "::warning::ADO build ${BUILD_ID} is definition '${DEF_ID}', not arcade-pr (${ADO_BUILD_DEFINITION_ID}); refusing."; emit_none
          fi
          if [ "${RESULT}" != "failed" ]; then
            echo "::warning::ADO build ${BUILD_ID} did not fail (result='${RESULT}'); nothing to analyze."; emit_none
          fi
          if [ "${SRC_BRANCH}" != "refs/pull/${PR_NUMBER}/merge" ]; then
            echo "::warning::ADO build ${BUILD_ID} sourceBranch '${SRC_BRANCH}' does not match PR #${PR_NUMBER} (refs/pull/${PR_NUMBER}/merge); refusing to avoid posting to the wrong PR."; emit_none
          fi

          # Require the build's analyzed revision to equal the PR's CURRENT
          # head. gh-aw safe-output review comments carry no `commit_id` — they
          # target the current PR diff — so analyzing a stale revision would
          # produce inline suggestions that get rejected or land on the wrong
          # lines. If the PR has advanced since this build ran, skip: a newer
          # build/check for the current head will cover it.
          BUILD_PR_SHA=$(printf '%s' "${build_json}" | jq -r '.triggerInfo["pr.sourceSha"] // empty')
          CURRENT_HEAD=$(printf '%s' "${PR_JSON}" | jq -r '.head.sha // empty')
          # ADO builds GitHub's `refs/pull/<n>/merge` ref, so build_json.sourceVersion
          # is the merge commit GitHub produced at build time and equals the PR's
          # `merge_commit_sha` then. If the base branch advances (even with the PR
          # head unchanged) GitHub recomputes that merge and merge_commit_sha
          # changes, so this catches base-advance staleness the head check misses.
          BUILD_MERGE_SHA=$(printf '%s' "${build_json}" | jq -r '.sourceVersion // empty')
          CURRENT_MERGE=$(printf '%s' "${PR_JSON}" | jq -r '.merge_commit_sha // empty')
          # Fail CLOSED: if either the build's analyzed revision or the current
          # PR head can't be resolved, skip — we must not analyze a possibly
          # stale binlog against the current diff (inline comments have no
          # commit_id and target the current PR diff).
          if [ -z "${BUILD_PR_SHA}" ] || [ -z "${CURRENT_HEAD}" ]; then
            echo "::warning::Could not resolve build revision ('${BUILD_PR_SHA}') and/or current PR head ('${CURRENT_HEAD}'); skipping to avoid analyzing a stale binlog against the current diff."
            emit_none
          fi
          if [ "${BUILD_PR_SHA}" != "${CURRENT_HEAD}" ]; then
            echo "::warning::Build ${BUILD_ID} analyzed revision '${BUILD_PR_SHA}' but PR #${PR_NUMBER} head is now '${CURRENT_HEAD}'; skipping stale build (a newer build/check will cover the current revision)."
            emit_none
          fi
          # When both merge revisions are known and differ, the base branch moved
          # since the build — the binlog reflects an obsolete merge. Skip.
          if [ -n "${BUILD_MERGE_SHA}" ] && [ -n "${CURRENT_MERGE}" ] && [ "${BUILD_MERGE_SHA}" != "${CURRENT_MERGE}" ]; then
            echo "::warning::Build ${BUILD_ID} merge revision '${BUILD_MERGE_SHA}' but PR #${PR_NUMBER} current merge is '${CURRENT_MERGE}' (base branch advanced); skipping stale merge."
            emit_none
          fi
          # Consistent now: build revision == current PR head. Use it for
          # permalinks so they line up with the inline comments' diff target.
          HEAD_SHA="${CURRENT_HEAD}"
          echo "Analyzing build ${BUILD_ID} at PR head revision '${HEAD_SHA}'."

          # --- 5. Download every Logs_Build_* artifact and extract binlogs ---
          artifacts_json=$(curl -sSL --retry 3 "${ADO_API}/build/builds/${BUILD_ID}/artifacts?api-version=7.1")
          mapfile -t names < <(printf '%s' "${artifacts_json}" | jq -r '.value // [] | map(select(.name | test("^Logs_Build_"))) | .[].name')
          [ "${#names[@]}" -eq 0 ] && { echo "::warning::No Logs_Build_* artifacts on build ${BUILD_ID}."; emit_none; }

          # Guards for untrusted PR-produced archives: cap the compressed
          # download and the reported uncompressed size per artifact, bound
          # extraction time, AND enforce a cumulative uncompressed budget across
          # all legs so many individually-small artifacts can't collectively
          # exhaust the runner's disk.
          MAX_ZIP_BYTES=524288000       # 500 MB compressed per artifact
          MAX_UNZIP_BYTES=2147483648    # 2 GB uncompressed per artifact
          MAX_TOTAL_BYTES=4294967296    # 4 GB uncompressed across all artifacts
          MAX_ZIP_ENTRIES=65536
          MAX_ZIP_METADATA_BYTES=16777216 # 16 MB central directory
          TOTAL_BYTES=0
          mkdir -p /tmp/binlogs
          count=0
          staged_legs=0
          ai=0
          for name in "${names[@]}"; do
            # `name` is PR-controlled ADO artifact metadata and the
            # `^Logs_Build_` filter only anchors the prefix, so sanitize it
            # before using it in any on-disk path (guards against `/` or `..`
            # traversal); keep the original `name` for the artifacts_json lookup.
            safe_name=$(printf '%s' "${name}" | tr -c 'A-Za-z0-9._-' '_')
            ai=$((ai + 1))
            url=$(printf '%s' "${artifacts_json}" | jq -r --arg n "${name}" '.value[] | select(.name==$n) | .resource.downloadUrl // empty')
            [ -z "${url}" ] && continue
            rm -rf /tmp/ax /tmp/a.zip
            mkdir -p /tmp/ax
            # Download to a file, never a pipe: curl retries transient
            # 5xx/429/timeouts but can only rewind seekable output, so through
            # a pipe the retried body is APPENDED — a 503 error page followed
            # by a retry yields a corrupt `<error page><zip>` that still exits
            # 0. `--fail` keeps error bodies off disk.
            # `ulimit -f` is only a disk backstop for a response that declares
            # no Content-Length; the `-ge MAX_ZIP_BYTES` guard below is
            # authoritative. Divide by 512 so the cap is >= MAX_ZIP_BYTES under
            # either block-size reading (bash uses 1024, POSIX says 512).
            # SIGXFSZ is ignored so hitting the cap is an ordinary write error
            # (23) rather than a "File size limit exceeded (core dumped)" log.
            (
              ulimit -f $((MAX_ZIP_BYTES / 512))
              trap '' XFSZ
              curl -sSL --fail --retry 3 --retry-delay 2 --max-time 600 -o /tmp/a.zip "${url}"
            ) 2>/dev/null
            curl_rc=$?
            ZIP_BYTES=$(stat -c%s /tmp/a.zip 2>/dev/null || echo 0)
            if [ "${ZIP_BYTES}" -eq 0 ]; then
              echo "::warning::Skipping ${name}: empty or failed download."; continue
            fi
            if [ "${ZIP_BYTES}" -ge "${MAX_ZIP_BYTES}" ]; then
              echo "::warning::Skipping ${name}: download reached the ${MAX_ZIP_BYTES}-byte cap."; continue
            fi
            # After the size guards: hitting the ulimit cap is reported as an
            # oversized artifact above, not as a generic transfer failure.
            if [ "${curl_rc}" -ne 0 ]; then
              echo "::warning::Skipping ${name}: download failed or was truncated (curl exit ${curl_rc})."; continue
            fi
            # --- Validate ZIP entry metadata before extraction ---
            # Read only the bounded ZIP trailer first. ZipFile eagerly materializes
            # the central directory, so its entry-count check would otherwise run
            # only after an attacker-controlled allocation. The preflight also
            # replaces the earlier unbounded `unzip -Zt` size probe.
            UNCOMP=$(timeout 60 python3 - /tmp/a.zip "${MAX_ZIP_ENTRIES}" "${MAX_ZIP_METADATA_BYTES}" 2>/dev/null <<'PY'
          import os
          import stat
          import struct
          import sys
          import zipfile

          archive_path = sys.argv[1]
          max_entries = int(sys.argv[2])
          max_metadata_bytes = int(sys.argv[3])
          eocd_struct = struct.Struct("<4s4H2LH")
          zip64_locator_struct = struct.Struct("<4sLQL")
          zip64_eocd_struct = struct.Struct("<4sQ2H2L4Q")

          def invalid_archive():
              raise SystemExit(6)

          try:
              file_size = os.path.getsize(archive_path)
              if file_size < eocd_struct.size:
                  invalid_archive()
              tail_size = min(file_size, eocd_struct.size + 65535)
              with open(archive_path, "rb") as archive_file:
                  archive_file.seek(file_size - tail_size)
                  tail = archive_file.read(tail_size)
                  search_end = len(tail)
                  while True:
                      eocd_index = tail.rfind(b"PK\x05\x06", 0, search_end)
                      if eocd_index < 0:
                          invalid_archive()
                      if eocd_index + eocd_struct.size <= len(tail):
                          eocd = eocd_struct.unpack_from(tail, eocd_index)
                          if eocd_index + eocd_struct.size + eocd[-1] == len(tail):
                              break
                      search_end = eocd_index

                  eocd_offset = file_size - tail_size + eocd_index
                  (
                      _,
                      disk_number,
                      central_directory_disk,
                      entries_on_disk,
                      entry_count,
                      central_directory_size,
                      central_directory_offset,
                      _,
                  ) = eocd
                  trailer_offset = eocd_offset
                  locator_offset = eocd_offset - zip64_locator_struct.size
                  locator_data = b""
                  if locator_offset >= 0:
                      archive_file.seek(locator_offset)
                      locator_data = archive_file.read(zip64_locator_struct.size)
                  has_zip64_locator = (
                      len(locator_data) == zip64_locator_struct.size
                      and locator_data[:4] == b"PK\x06\x07"
                  )

                  if has_zip64_locator:
                      locator_signature, zip64_disk, zip64_offset, total_disks = (
                          zip64_locator_struct.unpack(locator_data)
                      )
                      if locator_signature != b"PK\x06\x07" or zip64_disk != 0 or total_disks != 1:
                          invalid_archive()

                      archive_file.seek(zip64_offset)
                      zip64_data = archive_file.read(zip64_eocd_struct.size)
                      if len(zip64_data) != zip64_eocd_struct.size:
                          invalid_archive()
                      (
                          zip64_signature,
                          zip64_record_size,
                          _,
                          _,
                          disk_number,
                          central_directory_disk,
                          entries_on_disk,
                          entry_count,
                          central_directory_size,
                          central_directory_offset,
                      ) = zip64_eocd_struct.unpack(zip64_data)
                      if (
                          zip64_signature != b"PK\x06\x06"
                          or zip64_record_size < 44
                          or zip64_offset + 12 + zip64_record_size != locator_offset
                          or disk_number != 0
                          or central_directory_disk != 0
                          or entries_on_disk != entry_count
                      ):
                          invalid_archive()
                      trailer_offset = zip64_offset
                  elif (
                      disk_number != 0
                      or central_directory_disk != 0
                      or entries_on_disk != entry_count
                  ):
                      invalid_archive()

                  if entry_count > max_entries:
                      raise SystemExit(4)
                  if central_directory_size > max_metadata_bytes:
                      raise SystemExit(5)
                  if (
                      central_directory_offset > trailer_offset
                      or central_directory_size > trailer_offset - central_directory_offset
                      or (entry_count and central_directory_size < entry_count * 46)
                  ):
                      invalid_archive()

              with zipfile.ZipFile(archive_path) as archive:
                  entries = archive.infolist()
                  if len(entries) != entry_count or archive.start_dir != central_directory_offset:
                      invalid_archive()
                  uncompressed_size = 0
                  for entry in entries:
                      name = entry.filename.replace("\\", "/")
                      parts = name.split("/")
                      if (
                          not name
                          or "\0" in name
                          or name.startswith("/")
                          or ".." in parts
                          or (len(parts[0]) >= 2 and parts[0][0].isalpha() and parts[0][1] == ":")
                      ):
                          raise SystemExit(2)
                      file_type = stat.S_IFMT((entry.external_attr >> 16) & 0xFFFF)
                      if file_type not in (0, stat.S_IFREG, stat.S_IFDIR):
                          raise SystemExit(3)
                      uncompressed_size += entry.file_size
          except (OSError, OverflowError, struct.error, ValueError, zipfile.BadZipFile):
              invalid_archive()

          print(uncompressed_size)
          PY
            )
            zscan_rc=$?
            if [ "${zscan_rc}" -ne 0 ]; then
              case "${zscan_rc}" in
                2) echo "::warning::Skipping ${name}: archive has a suspicious entry path." ;;
                3) echo "::warning::Skipping ${name}: archive has a symlink, device, or other unsupported entry type." ;;
                4) echo "::warning::Skipping ${name}: archive exceeds the ${MAX_ZIP_ENTRIES}-entry limit." ;;
                5) echo "::warning::Skipping ${name}: archive central directory exceeds the ${MAX_ZIP_METADATA_BYTES}-byte limit." ;;
                6) echo "::warning::Skipping ${name}: archive structure is invalid or inconsistent." ;;
                *) echo "::warning::Skipping ${name}: archive validation failed or timed out." ;;
              esac
              continue
            fi
            # ZIP64 sizes can reach ~20 digits, overflowing Bash's signed
            # 64-bit `-gt` (and the `$((...))` below), which under `set +e`
            # would let an oversized archive through. More digits than the
            # limit is unambiguously larger, so reject on length first.
            if ! printf '%s' "${UNCOMP}" | grep -qE '^[0-9]+$'; then
              echo "::warning::Skipping ${name}: could not determine uncompressed size."; continue
            fi
            if [ "${#UNCOMP}" -gt "${#MAX_UNZIP_BYTES}" ]; then
              echo "::warning::Skipping ${name}: uncompressed size has ${#UNCOMP} digits, exceeding the ${MAX_UNZIP_BYTES} guard (possible zip bomb)."; continue
            fi
            if [ "${UNCOMP}" -gt "${MAX_UNZIP_BYTES}" ]; then
              echo "::warning::Skipping ${name}: uncompressed size ${UNCOMP} exceeds ${MAX_UNZIP_BYTES} guard (possible zip bomb)."; continue
            fi
            if [ $((TOTAL_BYTES + UNCOMP)) -gt "${MAX_TOTAL_BYTES}" ]; then
              echo "::warning::Cumulative uncompressed budget ${MAX_TOTAL_BYTES} reached at ${name}; stopping extraction."; break
            fi
            # --- Extract validated binlogs ---
            # Preserve in-archive paths under a fresh directory so duplicate
            # basenames in separate folders do not overwrite each other.
            # Use the same ZipFile parser that was validated above. Info-ZIP also
            # interprets mode-bearing extra fields, so `unzip` could materialize
            # a validated regular entry as a symlink or special file.
            EXTRACTED=$(timeout 120 python3 - /tmp/a.zip /tmp/ax 2>/dev/null <<'PY'
          import os
          import shutil
          import sys
          import zipfile

          archive_path = sys.argv[1]
          destination_root = os.path.realpath(sys.argv[2])
          extracted = 0
          with zipfile.ZipFile(archive_path) as archive:
              for entry in archive.infolist():
                  name = entry.filename.replace("\\", "/")
                  if entry.is_dir() or not name.endswith(".binlog"):
                      continue
                  destination = os.path.realpath(
                      os.path.join(destination_root, *name.split("/"))
                  )
                  if os.path.commonpath((destination_root, destination)) != destination_root:
                      raise RuntimeError("archive entry escaped extraction root")
                  os.makedirs(os.path.dirname(destination), exist_ok=True)
                  with archive.open(entry) as source, open(destination, "wb") as target:
                      shutil.copyfileobj(source, target, length=1024 * 1024)
                  extracted += 1
          print(extracted)
          PY
            )
            extract_rc=$?
            if [ "${extract_rc}" -ne 0 ] || ! printf '%s' "${EXTRACTED}" | grep -qE '^[0-9]+$'; then
              echo "::warning::Skipping ${name}: extraction failed or timed out."; continue
            fi
            if [ "${EXTRACTED}" -eq 0 ]; then
              echo "::warning::Skipping ${name}: archive contains no binlog."; continue
            fi
            # --- Stage extracted binlogs ---
            # Consume the budget only once the archive actually extracted, so a
            # skipped leg can't exhaust it and force later legs to be dropped.
            TOTAL_BYTES=$((TOTAL_BYTES + UNCOMP))
            i=0
            leg_staged=0
            while IFS= read -r bl; do
              [ -f "${bl}" ] || continue
              # Prefixing with the artifact index (`ai`) and per-file counter
              # (`i`) keeps destinations unique, so neither a cross-artifact
              # sanitize collision nor same-basename entries can overwrite a
              # staged binlog. `safe_name` is kept only for readability.
              dest="/tmp/binlogs/${ai}_${i}_${safe_name}.binlog"
              # Count only a successful copy — `set +e` is on, so a failed `cp`
              # must not inflate the counts.
              if cp "${bl}" "${dest}"; then
                count=$((count + 1))
                i=$((i + 1))
                leg_staged=1
              else
                echo "::warning::Failed to stage ${bl}; skipping."
              fi
            done < <(find /tmp/ax -type f -name '*.binlog')
            # This leg produced at least one usable binlog.
            [ "${leg_staged}" -eq 1 ] && staged_legs=$((staged_legs + 1))
          done
          echo "Extracted ${count} binlog(s) from ${staged_legs}/${#names[@]} legs into /tmp/binlogs:"
          ls -la /tmp/binlogs || true
          [ "${count}" -eq 0 ] && { echo "::warning::No *.binlog found in any Logs_Build_* artifact of build ${BUILD_ID}."; emit_none; }
          # Fail CLOSED on a partial set: if any leg yielded no usable binlog we
          # cannot see the whole build, and activating anyway could let the
          # agent mis-classify a real break in a missing leg as a clean compile.
          # A later build/check will re-trigger the analysis.
          if [ "${staged_legs}" -ne "${#names[@]}" ]; then
            echo "::warning::Only ${staged_legs} of ${#names[@]} Logs_Build_* legs produced a usable binlog; skipping to avoid analyzing an incomplete build (a missing leg could be the one that failed)."
            emit_none
          fi

          # The download/extract loop above can take minutes. Re-read the PR
          # head right before activating and fail CLOSED if it moved or can't
          # be resolved: a force-push during that window would otherwise leave
          # the analyzed binlog stale relative to the current diff (inline
          # comments carry no commit_id and target the current diff).
          LATEST_PR=$(gh api "repos/${GH_AW_REPO}/pulls/${PR_NUMBER}" 2>/dev/null)
          LATEST_HEAD=$(printf '%s' "${LATEST_PR}" | jq -r '.head.sha // empty')
          LATEST_MERGE=$(printf '%s' "${LATEST_PR}" | jq -r '.merge_commit_sha // empty')
          if [ -z "${LATEST_HEAD}" ] || [ "${LATEST_HEAD}" != "${HEAD_SHA}" ]; then
            echo "::warning::PR #${PR_NUMBER} head changed during artifact download ('${HEAD_SHA}' -> '${LATEST_HEAD}') or could not be re-resolved; skipping to avoid posting stale-build suggestions against the new diff."
            emit_none
          fi
          # The base branch may also have advanced during the download; if the
          # merge revision moved from what the build analyzed, skip (stale merge).
          if [ -n "${BUILD_MERGE_SHA}" ] && [ -n "${LATEST_MERGE}" ] && [ "${LATEST_MERGE}" != "${BUILD_MERGE_SHA}" ]; then
            echo "::warning::PR #${PR_NUMBER} merge revision changed during artifact download ('${BUILD_MERGE_SHA}' -> '${LATEST_MERGE}'); skipping stale merge."
            emit_none
          fi

          {
            echo "binlog-found=true"
            echo "pr-number=${PR_NUMBER}"
            echo "pr-head-sha=${HEAD_SHA}"
            echo "pr-merge-sha=${BUILD_MERGE_SHA}"
            echo "ado-build-id=${BUILD_ID}"
            echo "ado-build-url=${ADO_BUILD_UI}?buildId=${BUILD_ID}"
          } >> "$GITHUB_OUTPUT"

      - name: Upload analysis artifact
        if: steps.fetch.outputs.binlog-found == 'true'
        uses: actions/upload-artifact@v7.0.1
        with:
          name: build-failure-analysis-data
          path: /tmp/binlogs
          if-no-files-found: warn
          retention-days: 1

# Steps that run in the agent job. Because the top-level `if:` gates activation
# on `needs.fetch-binlog.outputs.binlog-found == 'true'`, these only run once
# binlogs have been retrieved from the failed Azure DevOps build.
steps:
  - name: Download analysis artifact
    uses: actions/download-artifact@v8.0.1
    with:
      name: build-failure-analysis-data
      path: /tmp/binlogs

  - name: Export agent context
    id: agent-context
    shell: bash
    env:
      GH_AW_BINLOG_FOUND_VALUE: ${{ needs.fetch-binlog.outputs.binlog-found }}
      GH_AW_PR_NUMBER_VALUE: ${{ needs.fetch-binlog.outputs.pr-number }}
      GH_AW_PR_HEAD_SHA_VALUE: ${{ needs.fetch-binlog.outputs.pr-head-sha }}
      GH_AW_PR_MERGE_SHA_VALUE: ${{ needs.fetch-binlog.outputs.pr-merge-sha }}
      GH_AW_ADO_BUILD_URL_VALUE: ${{ needs.fetch-binlog.outputs.ado-build-url }}
      GH_AW_GITHUB_WORKSPACE: ${{ github.workspace }}
      GH_AW_REPO_URL_VALUE: ${{ github.server_url }}/${{ github.repository }}
      GH_AW_RUN_URL_VALUE: ${{ github.server_url }}/${{ github.repository }}/actions/runs/${{ github.run_id }}
    run: |
      # The agent reads these values from a file at a fixed path, not from
      # environment variables: Copilot CLI's system prompt forbids inspecting
      # the process environment, so an agent told to read env vars gives up
      # with `report_incomplete`. The prompt is rendered in the activation
      # job, before this step runs, so the values cannot be put in the prompt
      # either. `/tmp/gh-aw` is mounted into the agent sandbox and is outside
      # the workspace, so the file does not show up as a change in the repo.
      #
      # The binlogs are mounted into the binlog-mcp container at
      # `/data/binlogs`. Build the list of in-container binlog paths (one per
      # build leg) that the agent should query. `GH_AW_BINLOG_PATH` is the
      # first entry for tools/prompts that expect a single path.
      CONTEXT_FILE=/tmp/gh-aw/build-failure-analysis/context.txt
      mkdir -p "$(dirname "$CONTEXT_FILE")"
      BINLOG_DIR="/data/binlogs"
      LIST=""
      if [ "${GH_AW_BINLOG_FOUND_VALUE:-false}" = "true" ] && [ -d /tmp/binlogs ]; then
        for f in /tmp/binlogs/*.binlog; do
          [ -f "$f" ] || continue
          LIST="${LIST}${BINLOG_DIR}/$(basename "$f")"$'\n'
        done
      fi
      # `shell: bash` puts this step under `-eo pipefail`, so take the first
      # entry with a parameter expansion instead of `printf | head -1`: a pipe
      # whose reader exits early would raise SIGPIPE and abort the step.
      FIRST=${LIST%%$'\n'*}
      {
        echo "GH_AW_BUILD_OUTCOME=failure"
        echo "GH_AW_BINLOG_DIR=${BINLOG_DIR}"
        echo "GH_AW_BINLOG_PATH=${FIRST}"
        echo "GH_AW_BINLOG_HOST_PATH=${GH_AW_ADO_BUILD_URL_VALUE}"
        echo "GH_AW_PR_NUMBER=${GH_AW_PR_NUMBER_VALUE}"
        echo "GH_AW_PR_HEAD_SHA=${GH_AW_PR_HEAD_SHA_VALUE}"
        echo "GH_AW_PR_MERGE_SHA=${GH_AW_PR_MERGE_SHA_VALUE}"
        echo "GH_AW_WORKSPACE=${GH_AW_GITHUB_WORKSPACE}"
        echo "GH_AW_REPO_URL=${GH_AW_REPO_URL_VALUE}"
        echo "GH_AW_RUN_URL=${GH_AW_RUN_URL_VALUE}"
        echo "GH_AW_BINLOG_LIST<<GH_AW_EOF"
        printf '%s' "$LIST"
        echo "GH_AW_EOF"
      } > "$CONTEXT_FILE"
      cat "$CONTEXT_FILE"

tools:
  github:
    toolsets: [pull_requests, repos]
  bash:
    - "cat"
    - "head"
    - "tail"
    - "grep"
    - "wc"
    - "sort"
    - "uniq"
    - "ls"
    - "find"
    # binlog-mcp is also mounted as a CLI wrapper (…/mcp-cli/bin/binlog-mcp);
    # allow it so the agent can query the binlogs via the wrapper when it does
    # not call the MCP tool natively.
    - "binlog-mcp:*"

safe-outputs:
  messages:
    footer: "> 🤖 **Automated content by GitHub Copilot.** Generated by the [{workflow_name}]({agentic_workflow_url}) workflow.{ai_credits_suffix} · [◷]({history_link})"
  # `check_run` carries no native issue/PR context for gh-aw, so the agent must
  # target the resolved PR explicitly (`target: "*"`) using `GH_AW_PR_NUMBER`.
  report-failure-as-issue: false
  add-comment:
    max: 5
    target: "*"
    # Hiding superseded comments is scoped to the posting workflow's id
    # (`GH_AW_WORKFLOW_ID`, the workflow FILE stem — here
    # `build-failure-analysis` vs `build-failure-analysis-command`), so this
    # workflow only ever hides its own comments: a re-run via
    # `/analyze-build-failure` leaves this stale automatic analysis visible next
    # to the fresh one. dotnet/sdk fixes that with the object form
    # (`hide-older-comments: {enabled: true, match: [...]}`), but the gh-aw
    # v0.77.5 schema this repo pins types `hide-older-comments` as a
    # `templatable_boolean` with no object/`match` variant, so it cannot be
    # expressed here. Fixed by bumping the compiler, not by editing this line.
    hide-older-comments: true
  create-pull-request-review-comment:
    max: 25
    target: "*"
  noop:
    max: 5
    report-as-issue: false
---

<!--
  Body provided by shared/build-failure-analysis-shared.md.

  All build-failure analysis expertise (binlog parsing, error grouping,
  suggestion authoring) lives in the reusable agent at
  .github/agents/build-failure-analyst.agent.md.
-->
