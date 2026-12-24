using System.Text.Json;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Hooks;

internal static class HookScripts
{
    internal static string Script(RunnerProfile profile, string queue, HookEventKind kind, string? chained, bool ignore = false, bool legacy = false)
    {
        string eventKind = kind == HookEventKind.JobStarted ? "JobStarted" : "JobCompleted";
        if (OperatingSystem.IsWindows())
        {
            return """
                $ErrorActionPreference = 'Stop'
                try {
                  $event = [ordered]@{ schemaVersion=1; kind=__KIND__; runnerId=__RUNNER__; timestamp=[DateTimeOffset]::UtcNow.ToString('o'); repository=$env:GITHUB_REPOSITORY; workflow=$env:GITHUB_WORKFLOW; job=$env:GITHUB_JOB; runId=$env:GITHUB_RUN_ID; runNumber=$env:GITHUB_RUN_NUMBER; refName=$env:GITHUB_REF_NAME; sha=$env:GITHUB_SHA; actor=$env:GITHUB_ACTOR }
                  $dir = __QUEUE__
                  [IO.Directory]::CreateDirectory($dir) | Out-Null
                  $name = [Guid]::NewGuid().ToString('N')
                  $temp = Join-Path $dir ($name + '.tmp')
                  $final = Join-Path $dir ($name + '.json')
                  [IO.File]::WriteAllText($temp, (ConvertTo-Json -InputObject $event -Compress))
                  [IO.File]::Move($temp, $final)
                } catch { Write-Warning "BuildPane hook telemetry failed: $($_.Exception.Message)" }
                __CHAIN__
                __FINAL__
                """.ReplaceLineEndings("\n").Replace("__KIND__", Ps(eventKind)).Replace("__RUNNER__", Ps(profile.Id)).Replace("__QUEUE__", Ps(queue)).Replace("__CHAIN__", legacy ? LegacyPs(chained) : ChainPs(chained, ignore)).Replace("__FINAL__", legacy ? "exit 0" : "exit $code");
        }
        return """
            #!/bin/sh
            (
              dir=__QUEUE__
              mkdir -p "$dir" || exit 0
              name="$$.$RANDOM"
              temp="$dir/$name.tmp"
              final="$dir/$name.json"
              trap 'rm -f "$temp" 2>/dev/null; exit 0' 0 1 2 15
              {
                printf '{"schemaVersion":1,"kind":__KIND__,"runnerId":__RUNNER__,"timestamp":"%s"' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
                for field in repository:GITHUB_REPOSITORY workflow:GITHUB_WORKFLOW job:GITHUB_JOB runId:GITHUB_RUN_ID runNumber:GITHUB_RUN_NUMBER refName:GITHUB_REF_NAME sha:GITHUB_SHA actor:GITHUB_ACTOR; do
                  key=${field%%:*}; variable=${field#*:}; value=$(eval "printf '%s' \"\${$variable-}\"")
                  printf ',"%s":' "$key"
                  printf '%s' "$value" | awk 'BEGIN { printf "\"" } { if (NR > 1) printf "\\n"; for (i=1;i<=length($0);i++) { c=substr($0,i,1); if (c=="\"") printf "\\\""; else if (c=="\\") printf "\\\\"; else if (c=="\t") printf "\\t"; else if (c=="\r") printf "\\r"; else if (c ~ /[[:cntrl:]]/) printf "\\u%04x", 0; else printf "%s",c } } END { printf "\"" }'
                done
                printf '}\n'
              } > "$temp" && mv -f "$temp" "$final"
            ) 2>/dev/null || :
            __CHAIN__
            __FINAL__
            """.ReplaceLineEndings("\n").Replace("__KIND__", JsonSerializer.Serialize(eventKind)).Replace("__RUNNER__", JsonSerializer.Serialize(profile.Id)).Replace("__QUEUE__", Sh(queue)).Replace("__CHAIN__", legacy ? LegacySh(chained) : ChainSh(chained, ignore)).Replace("__FINAL__", legacy ? "exit 0" : "exit \"$code\"");
    }

    private static string Ps(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    private static string Sh(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string ChainPs(string? path, bool ignore) => "$code = 0" + (path is null ? "" : "\n$global:LASTEXITCODE = 0\n$old = " + Ps(path) + "\n$missing = !(Test-Path -LiteralPath $old -PathType Leaf)\nif ($missing) { $code = 127; Write-Warning 'BuildPane chained hook is missing' } else { try { & $old; if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { $code = $LASTEXITCODE } } catch { $code = 1; Write-Warning \"BuildPane chained hook failed: $($_.Exception.Message)\" } }\nif ($code -ne 0 -and !$missing) { Write-Warning '" + (ignore ? "BuildPane chained hook failed (job continues)" : "BuildPane chained hook failed") + "'" + (ignore ? "; $code = 0" : "") + " }");
    private static string ChainSh(string? path, bool ignore) => "code=0" + (path is null ? "" : "\nmissing=0\nif [ ! -f " + Sh(path) + " ]; then code=127; missing=1; printf '%s\\n' 'BuildPane chained hook is missing' >&2; elif [ -x " + Sh(path) + " ]; then " + Sh(path) + " || code=$?; else case " + Sh(path) + " in *.sh) sh " + Sh(path) + " || code=$?;; *) " + Sh(path) + " || code=$?;; esac; fi\nif [ \"$code\" -ne 0 ] && [ \"$missing\" -eq 0 ]; then printf '%s\\n' '" + (ignore ? "BuildPane chained hook failed (job continues)" : "BuildPane chained hook failed") + "' >&2;" + (ignore ? " code=0;" : "") + " fi");

    private static string LegacyPs(string? path) => path is null ? "" : "try { $old = " + Ps(path) + "; if ($old -match '\\.ps1$') { & $old } else { & $old }; if ($LASTEXITCODE -ne 0) { Write-Warning 'BuildPane chained hook failed (job continues)' } } catch { Write-Warning 'BuildPane chained hook failed (job continues)' }";
    private static string LegacySh(string? path) => path is null ? "" : "if [ -f " + Sh(path) + " ]; then if [ -x " + Sh(path) + " ]; then " + Sh(path) + "; else case " + Sh(path) + " in *.sh) sh " + Sh(path) + ";; *) " + Sh(path) + ";; esac; fi || printf '%s\\n' 'BuildPane chained hook failed (job continues)' >&2; fi";
}
