# Claude Code hook -> Snowfall fan lighting. Usage: claude-signal.ps1 done|ask|clear
# Silent no-op when Snowfall isn't running.
param([ValidateSet('done', 'ask', 'clear')][string]$State)
try {
    $s = (Get-Content "$env:APPDATA\Snowfall\assistant\mcp.json" -Raw | ConvertFrom-Json).mcpServers.snowfall
    $body = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"claude_signal","arguments":{"state":"' + $State + '"}}}'
    $null = Invoke-RestMethod -Uri $s.url -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 2 `
        -Headers @{ Authorization = $s.headers.Authorization; Accept = 'application/json, text/event-stream' }
} catch { }
