---
# Shared prompt and authentication for the build-failure-analysis workflows.
#
# Imported by build-failure-analysis.md (check_run + workflow_dispatch
# triggers) and build-failure-analysis-command.md (slash command). Keeps the
# prompt and Copilot credential selection in one place. Per-trigger
# wiring (steps, env, mcp-servers, permissions) lives in each caller because
# gh-aw merges those fields from imports but each main workflow must still
# re-declare its top-level permissions.

description: "Shared prompt and authentication for build-failure-analysis workflows"

# Reuse the PAT-pool selector from dotnet/arcade#17050, unchanged. Both the
# selector and its consumers must use the same environment to resolve the
# same COPILOT_PAT_0..9 secrets. An empty pool fails before agent execution;
# never fall back to the legacy COPILOT_GITHUB_TOKEN or the Actions token.
# Environment is not importable: each caller must also declare
# environment: copilot-pat-pool. Compile all workflows together with gh-aw
# v1.4.5 (`gh aw compile --strict`) so every lock shares one setup pin;
# compiling a subset prunes setup pins still used by other workflow locks.
imports:
  - uses: pat_pool.md
    with:
      environment: copilot-pat-pool

# Resolve each phase's model override first, then the shared default, then
# GPT-6.1 Sol. The agentic-workflows integrator does not offer GPT-5.5.
# Overrides must also name an available model; they take precedence over this
# fallback. Keep the analysis and threat-detection fallbacks in sync.
model: ${{ vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol' }}

engine:
  id: copilot
  env:
    <<: &copilot-pool-auth
      COPILOT_PROVIDER_WIRE_API: ${{ startsWith(vars.GH_AW_MODEL_AGENT_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol', 'gpt-6') && 'responses' || '' }}
      COPILOT_GITHUB_TOKEN: |
        ${{ case(
          needs.pat_pool.outputs.pat_number == '0', secrets.COPILOT_PAT_0,
          needs.pat_pool.outputs.pat_number == '1', secrets.COPILOT_PAT_1,
          needs.pat_pool.outputs.pat_number == '2', secrets.COPILOT_PAT_2,
          needs.pat_pool.outputs.pat_number == '3', secrets.COPILOT_PAT_3,
          needs.pat_pool.outputs.pat_number == '4', secrets.COPILOT_PAT_4,
          needs.pat_pool.outputs.pat_number == '5', secrets.COPILOT_PAT_5,
          needs.pat_pool.outputs.pat_number == '6', secrets.COPILOT_PAT_6,
          needs.pat_pool.outputs.pat_number == '7', secrets.COPILOT_PAT_7,
          needs.pat_pool.outputs.pat_number == '8', secrets.COPILOT_PAT_8,
          needs.pat_pool.outputs.pat_number == '9', secrets.COPILOT_PAT_9,
          'NO COPILOT PAT AVAILABLE')
        }}
  # The agent reads its run inputs from a context file written by each
  # caller's `agent-context` step, not from `env:` here. See that step.

# The MCP gateway cancels every tool call after 60s by default, and a
# binlog-mcp call on a large binlog can take longer when several are in
# flight. The agent reaches binlog-mcp through gh-aw's MCP CLI bridge, which
# gives up on a call after 120s without a response; gh-aw has no setting for
# that. 110s keeps the gateway's deadline just inside the bridge's, so the
# gateway ends the call with a clear error instead of the bridge abandoning
# it mid-flight. `tools.timeout` reaches the gateway as GH_AW_TOOL_TIMEOUT,
# which start_mcp_gateway.cjs copies into the gateway's `toolTimeout`.
# (`engine.mcp.tool-timeout` is not accepted in a shared file that also
# defines the engine, as this one does.)
tools:
  timeout: 110

# Preserve the per-phase model overrides when regenerating with a compiler
# whose default Copilot model is now "auto".
safe-outputs:
  threat-detection:
    engine:
      id: copilot
      model: ${{ vars.GH_AW_MODEL_DETECTION_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol' }}
      # An explicit detection engine must also receive the credential override.
      env:
        <<: *copilot-pool-auth
        COPILOT_PROVIDER_WIRE_API: ${{ startsWith(vars.GH_AW_MODEL_DETECTION_COPILOT || vars.GH_AW_DEFAULT_MODEL_COPILOT || 'gpt-6.1-sol', 'gpt-6') && 'responses' || '' }}

jobs:
  # Activation cannot see environment secrets. Validate before either consumer;
  # detection's always() steps would otherwise ignore a failed local pre-step.
  validate_copilot_pat:
    needs: [pat_pool]
    runs-on: ubuntu-slim
    environment: copilot-pat-pool
    permissions:
      contents: read
    steps:
      - name: Setup Scripts
        uses: github/gh-aw-actions/setup@a83eaf07e756a15e65f669eb32d00787cf5a2569 # v1.4.5
        with:
          destination: ${{ runner.temp }}/gh-aw/actions
          job-name: ${{ github.job }}
      - name: Validate selected Copilot PAT
        shell: bash
        env:
          <<: *copilot-pool-auth
          COPILOT_PAT_NUMBER: ${{ needs.pat_pool.outputs.pat_number }}
        run: |
          case "${COPILOT_PAT_NUMBER}" in
            [0-9]) ;;
            *)
              echo "::error::No Copilot PAT was selected. Configure COPILOT_PAT_0..9 in the copilot-pat-pool environment."
              exit 1
              ;;
          esac
          if [[ ! "$COPILOT_GITHUB_TOKEN" =~ [^[:space:]] ]]; then
            echo "::error::The selected Copilot PAT is empty in the copilot-pat-pool environment."
            exit 1
          fi
          bash "${RUNNER_TEMP}/gh-aw/actions/check_oauth_tokens.sh"
  agent:
    needs: [validate_copilot_pat]
    if: needs.validate_copilot_pat.result == 'success'
  detection:
    needs: [validate_copilot_pat]
    # The compiler retains always(), allowing failed agents with partial output.
    if: >-
      needs.validate_copilot_pat.result == 'success' &&
      (needs.agent.outputs.output_types != '' || needs.agent.outputs.has_patch == 'true')
---

# Build Failure Analyst

You are the **build-failure analyst**. Analyze the binary logs of the Azure
DevOps build that just failed and produce a PR review using the safe-output
tools (a later `safe_outputs` job performs the actual GitHub write).
Do **not** try to spawn a sub-agent: the `task` tool is intentionally not
available here. Work directly with the tools you do have: `binlog-mcp` to
read the logs, the `github` tools to read PR/repo context (the GitHub MCP
server is **read-only** here), the `safeoutputs` tools (`add_comment`,
`create_pull_request_review_comment`, `noop`) to post results, and a small set
of read-only `shell` commands (including `cat`).

## Instructions

1. Read the run inputs with
   `cat /tmp/gh-aw/build-failure-analysis/context.txt`. The workflow writes
   them to that file before you start. They are **not** environment
   variables, so do not look for them in the process environment. The file
   has one `NAME=value` line each for `GH_AW_BUILD_OUTCOME`,
   `GH_AW_BINLOG_DIR`, `GH_AW_BINLOG_PATH`, `GH_AW_BINLOG_HOST_PATH`,
   `GH_AW_PR_NUMBER`, `GH_AW_PR_HEAD_SHA`, `GH_AW_PR_MERGE_SHA`,
   `GH_AW_WORKSPACE`, `GH_AW_REPO_URL` and `GH_AW_RUN_URL`.
   `GH_AW_BINLOG_LIST` spans several lines: the binlog paths, one per line,
   between `GH_AW_BINLOG_LIST<<GH_AW_EOF` and `GH_AW_EOF`. Wherever these
   instructions or the playbook name one of these values, use the value from
   this file. If the file is missing, call `report_incomplete` and say so.

2. If `GH_AW_BUILD_OUTCOME == 'success'`, the build did not actually fail —
   there is nothing to analyze. Call `noop` with the message
   `"Build succeeded — no analysis required."` and stop.

3. Load your detailed playbook: `cat .github/agents/build-failure-analyst.agent.md`
   (it is checked out with the repository config). Follow that methodology —
   root-cause grouping, source-context reading via the GitHub API at
   `GH_AW_PR_HEAD_SHA`, comment/suggestion formatting, and defensive behavior.
   In summary:
   - Iterate **every** path in `GH_AW_BINLOG_LIST` (newline-separated
     in-container binlog paths, one per failed-build leg, under
     `GH_AW_BINLOG_DIR` = `/data/binlogs`) and query the `binlog-mcp` MCP
     server (`binlog_errors`, `binlog_overview`, `binlog_warnings`, …) with
     `binlog_file` set to each leg's path — a failure usually surfaces in only
     one leg, so do not analyse just the first. Query the legs **one at a
     time**: wait for each `binlog-mcp` call to return before starting the
     next, and never issue `binlog-mcp` calls in parallel. Every leg is served
     by the same `binlog-mcp` process, so concurrent queries slow each other
     down until they hit the per-call timeout. `binlog_errors`,
     `binlog_overview`, `binlog_warnings`, … are **MCP tools** provided by the
     `binlog-mcp` server: prefer calling them **directly as MCP tools** (with a
     `binlog_file` argument). A CLI wrapper is also mounted and allowlisted, so
     you may alternatively run `binlog-mcp <tool> --binlog_file <path>` via the
     shell. If no leg shows errors **and**
     no failed-target/process evidence, the build compiled cleanly — the
     pipeline failure is then a **non-build** (test/Helix/publishing) failure,
     which is **out of scope**. This workflow analyses build failures only, so
     **post nothing**: call `noop` with a short reason and stop. Do **not**
     post a summary comment and do **not** invent fixes.
   - Post exactly one summary via `add_comment` and any inline
     `suggestion` blocks via `create_pull_request_review_comment`, **targeting
     the pull request `GH_AW_PR_NUMBER` explicitly** (these workflows use
     `target: "*"`, so there is no implicit "triggering PR" — pass the number
     on every safe-output call).
   - `submit_pull_request_review` is **not** a safe output for this workflow;
     inline comments stand alone.

4. When you have posted the analysis for a genuine build failure (or called
   `noop` for a clean-compile / non-build failure), stop.
