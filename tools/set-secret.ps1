# Записывает секрет в secrets.json под заданным именем. Ввод скрыт, значение нигде не печатается.
# Пример: pwsh -File tools/set-secret.ps1 ollama_api_key
param([Parameter(Mandatory)][string]$Name)
$path = Join-Path $PSScriptRoot '..\secrets.json' | Resolve-Path
$secure = Read-Host "Вставьте значение для $Name (ввод скрыт) и нажмите Enter" -AsSecureString
$value = [System.Net.NetworkCredential]::new('', $secure).Password.Trim()
if ($value.Length -lt 10) { Write-Host 'Слишком коротко — ничего не записано.'; exit 1 }
$json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
$json | Add-Member -NotePropertyName $Name -NotePropertyValue $value -Force
[System.IO.File]::WriteAllText($path, ($json | ConvertTo-Json -Depth 10), [System.Text.UTF8Encoding]::new($false))
Write-Host "Записано в secrets.json: $Name (длина $($value.Length))."
