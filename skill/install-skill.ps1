<#
.SYNOPSIS
  Installs the SuperCli skill into a project for Claude Code AND other agents.

.DESCRIPTION
  1. Downloads skill files into <ProjectDir>\.agents\skills\supercli
     (the shared, agent-agnostic home — any agent that reads .agents\skills gets it directly).
  2. Links it into <ProjectDir>\.claude\skills\supercli so Claude Code picks it up.
     Link type, by priority: directory junction (mklink /J — no admin/Dev Mode needed)
     > symbolic link (needs Dev Mode/admin) > copy.

.PARAMETER ProjectDir
  Target project root. Defaults to the current directory.

.PARAMETER Ref
  Git ref (branch/tag) to install from. Defaults to $env:SUPERCLI_SKILL_REF or 'master'.

.EXAMPLE
  .\install-skill.ps1
  .\install-skill.ps1 -ProjectDir C:\code\myapp
  $env:SUPERCLI_SKILL_REF="v1.0.0"; .\install-skill.ps1
  irm https://raw.githubusercontent.com/fengb3/SuperCli/master/skill/install-skill.ps1 | iex

  Override the download source (mirrors / air-gapped / local testing):
  $env:SUPERCLI_SKILL_BASE="http://localhost:8765"; .\install-skill.ps1
#>
param(
  [string]$ProjectDir = ".",
  [string]$Ref
)

if (-not $Ref) { $Ref = if ($env:SUPERCLI_SKILL_REF) { $env:SUPERCLI_SKILL_REF } else { "master" } }
$ErrorActionPreference = "Stop"

$Repo       = "fengb3/SuperCli"
if ($env:SUPERCLI_SKILL_BASE) { $Base = $env:SUPERCLI_SKILL_BASE }
else                           { $Base = "https://raw.githubusercontent.com/$Repo/$Ref/skill/supercli" }

$Project    = (Resolve-Path $ProjectDir).Path
$AgentsDir  = Join-Path $Project ".agents\skills\supercli"   # canonical home (shared across agents)
$ClaudeDir  = Join-Path $Project ".claude\skills"
$ClaudeLink = Join-Path $ClaudeDir "supercli"                # link for Claude Code

$Files = @(
  "SKILL.md",
  "references/getting-started.md",
  "references/commands.md",
  "references/arguments.md",
  "references/global-options.md",
  "references/filters.md",
  "references/output-formatting.md",
  "references/help-version.md",
  "references/di.md",
  "references/aot.md",
  "references/architecture.md"
)

New-Item -ItemType Directory -Force -Path $AgentsDir | Out-Null
New-Item -ItemType Directory -Force -Path $ClaudeDir | Out-Null

Write-Host "Installing SuperCli skill ($Repo@$Ref)" -ForegroundColor Cyan
Write-Host "  canonical : $AgentsDir"
Write-Host

foreach ($f in $Files) {
  $dest = Join-Path $AgentsDir $f
  $parent = Split-Path $dest -Parent
  if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
  try {
    Invoke-WebRequest -Uri "$Base/$f" -OutFile $dest -UseBasicParsing
    Write-Host "  ok  $f"
  } catch {
    Write-Host "  FAIL $f  ($($_.Exception.Message))" -ForegroundColor Red
    Write-Host "  Check Ref/base and network, then retry." -ForegroundColor Red
    exit 1
  }
}

Write-Host
Write-Host "Linking into Claude Code:" -ForegroundColor Cyan

function New-SkillLink {
  param([string]$Link, [string]$Target)

  # Something already there?
  if (Test-Path $Link) {
    $item = Get-Item $Link -Force
    $resolvedTarget = (Resolve-Path $Target).Path
    $pointsToUs = $false
    if ($item.Target) {
      foreach ($t in $item.Target) {
        $rp = Resolve-Path $t -ErrorAction SilentlyContinue
        if ($rp -and $rp.Path -eq $resolvedTarget) { $pointsToUs = $true; break }
      }
    }
    if ($pointsToUs) {
      Write-Host "  link already in place: $Link"
      return
    }
    Write-Host "  NOTE: $Link already exists — left as-is. Remove it and re-run to (re)link." -ForegroundColor Yellow
    return
  }

  # 1) Directory junction — no privilege required (same volume only).
  & cmd /c mklink /J "`"$Link`"" "`"$Target`"" | Out-Null
  if (Test-Path $Link) { Write-Host "  linked (junction): $Link -> $Target"; return }

  # 2) Symbolic link — needs Developer Mode or administrator.
  try {
    New-Item -ItemType SymbolicLink -Path $Link -Target $Target | Out-Null
    Write-Host "  linked (symlink): $Link -> $Target"; return
  } catch {}

  # 3) Copy — always works, but is not a link (can drift).
  Copy-Item -Path $Target -Destination $Link -Recurse -Force
  Write-Host "  copied: $Link (not a link — re-run install after edits to sync)" -ForegroundColor Yellow
}

New-SkillLink -Link $ClaudeLink -Target $AgentsDir

Write-Host
Write-Host "Done." -ForegroundColor Green
Write-Host "  - Claude Code reads : $ClaudeLink"
Write-Host "  - Other agents read : $AgentsDir"
Write-Host "The skill loads the next time the agent starts in: $Project"
