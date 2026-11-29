# Записывает ключ Gemini в secrets.json (gemini_api_key). Ключ вводится скрыто и нигде не печатается.
$path = Join-Path $PSScriptRoot '..\secrets.json' | Resolve-Path
$secure = Read-Host 'Вставьте ключ Gemini (ввод скрыт) и нажмите Enter' -AsSecureString
$key = [System.Net.NetworkCredential]::new('', $secure).Password.Trim()
if ($key.Length -lt 20) { Write-Host 'Ключ слишком короткий — ничего не записано.'; exit 1 }
$json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
$json.gemini_api_key = $key
$text = $json | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($path, $text, [System.Text.UTF8Encoding]::new($false))
Write-Host "Ключ записан в secrets.json (длина $($key.Length) символов)."
