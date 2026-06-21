#!/usr/bin/env bash
#
# install-skill.sh — install the SuperCli skill into a project for Claude Code AND other agents.
#
# The skill is written for *consumers* of the SuperCli NuGet package.
#
# What it does:
#   1. Downloads skill files into   <project>/.agents/skills/supercli
#      (the shared, agent-agnostic home — any agent that reads .agents/skills gets it directly).
#   2. Links it into                <project>/.claude/skills/supercli
#      so Claude Code picks it up.
#         - Linux / macOS : relative symlink (ln -s)            — portable across project moves
#         - Windows (git-bash/MSYS): directory junction (mklink /J) — no admin/Dev Mode needed
#         - last resort   : plain copy
#
# Usage:
#   ./install-skill.sh [project-dir]            # default: current directory
#   SUPERCLI_SKILL_REF=v1.0.0 ./install-skill.sh ./myapp
#   curl -fsSL https://raw.githubusercontent.com/fengb3/SuperCli/master/skill/install-skill.sh | bash
#   curl -fsSL .../install-skill.sh | bash -s -- ./my-project
#
# Optional overrides:
#   SUPERCLI_SKILL_REF  branch/tag to install from          (default: master)
#   SUPERCLI_SKILL_BASE full URL prefix to download from    (default: raw.githubusercontent.com/<repo>/<ref>/skill/supercli)
#
# On native Windows you may also use install-skill.ps1 (PowerShell).

set -euo pipefail

REPO="fengb3/SuperCli"
REF="${SUPERCLI_SKILL_REF:-master}"
BASE_URL="${SUPERCLI_SKILL_BASE:-https://raw.githubusercontent.com/${REPO}/${REF}/skill/supercli}"
PROJECT_DIR="${1:-.}"
PROJECT_DIR="${PROJECT_DIR%/}"

AGENTS_DIR="${PROJECT_DIR}/.agents/skills/supercli"    # canonical home (shared across agents)
CLAUDE_DIR="${PROJECT_DIR}/.claude/skills"
CLAUDE_LINK="${CLAUDE_DIR}/supercli"                   # link for Claude Code
REL_TARGET="../../.agents/skills/supercli"             # relative path: .claude/skills/ -> .agents/skills/supercli

FILES=(
  "SKILL.md"
  "references/getting-started.md"
  "references/commands.md"
  "references/arguments.md"
  "references/global-options.md"
  "references/filters.md"
  "references/output-formatting.md"
  "references/help-version.md"
  "references/di.md"
  "references/aot.md"
  "references/architecture.md"
)

command -v curl >/dev/null 2>&1 || { echo "ERROR: curl is required." >&2; exit 1; }

mkdir -p "$AGENTS_DIR" "$CLAUDE_DIR"

echo "Installing SuperCli skill (${REPO}@${REF})"
echo "  canonical : $AGENTS_DIR"
echo

for file in "${FILES[@]}"; do
  url="${BASE_URL}/${file}"
  dest="${AGENTS_DIR}/${file}"
  mkdir -p "$(dirname "$dest")"
  if curl -fsSL "$url" -o "$dest"; then
    echo "  ok  ${file}"
  else
    echo "  FAIL ${file}  (GET ${url})" >&2
    echo "  Check REF/base and network, then retry." >&2
    exit 1
  fi
done

echo
echo "Linking into Claude Code:"

# ---- link .claude/skills/supercli -> .agents/skills/supercli ----
link_claude() {
  # Already linked to our target? Compare canonical paths so the check is robust
  # across symlinks vs junctions and Windows /tmp-vs-/c path representations.
  if [ -e "$CLAUDE_LINK" ] || [ -L "$CLAUDE_LINK" ]; then
    link_real="$(readlink -f "$CLAUDE_LINK" 2>/dev/null || true)"
    agents_real="$(cd "$AGENTS_DIR" 2>/dev/null && pwd -P 2>/dev/null || true)"
    if [ -n "$link_real" ] && [ -n "$agents_real" ] && [ "$link_real" = "$agents_real" ]; then
      echo "  link already in place: $CLAUDE_LINK"
      return 0
    fi
    echo "  NOTE: $CLAUDE_LINK already exists — left as-is." >&2
    echo "        Remove it and re-run to (re)link the skill into Claude Code." >&2
    return 0
  fi

  case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*)
      # Windows: directory junction — no admin / Dev Mode required (same-volume only).
      local link_win target_win
      link_win="$(cygpath -w "$CLAUDE_LINK" 2>/dev/null || printf '%s' "$CLAUDE_LINK")"
      target_win="$(cygpath -w "$AGENTS_DIR" 2>/dev/null || printf '%s' "$AGENTS_DIR")"
      if MSYS_NO_PATHCONV=1 cmd /c mklink /J "$link_win" "$target_win" >/dev/null 2>&1; then
        echo "  linked (junction): $CLAUDE_LINK -> $AGENTS_DIR"
      else
        echo "  junction failed; falling back to copy" >&2
        cp -r "$AGENTS_DIR" "$CLAUDE_LINK"
        echo "  copied: $CLAUDE_LINK (not a link — re-run install after edits to sync)" >&2
      fi
      ;;
    *)
      # Unix: relative symlink (survives project moves / different checkout roots).
      if ln -s "$REL_TARGET" "$CLAUDE_LINK" 2>/dev/null; then
        echo "  linked (symlink): $CLAUDE_LINK -> $REL_TARGET"
      else
        echo "  symlink failed; falling back to copy" >&2
        cp -r "$AGENTS_DIR" "$CLAUDE_LINK"
        echo "  copied: $CLAUDE_LINK (not a link)" >&2
      fi
      ;;
  esac
}
link_claude

echo
echo "Done."
echo "  - Claude Code reads : $CLAUDE_LINK"
echo "  - Other agents read : $AGENTS_DIR"
echo "The skill loads the next time the agent starts in: $PROJECT_DIR"
