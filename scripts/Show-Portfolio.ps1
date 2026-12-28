<#
.SYNOPSIS
Show a decompressed portfolio record from DynamoDB Local, AWS or copied JSON.
.EXAMPLE
.\scripts\Show-Portfolio.ps1 EU2OPK -Language en
.EXAMPLE
.\scripts\Show-Portfolio.ps1 -PersonId jason -Version 2 -Environment Beta -Profile my-profile
.EXAMPLE
.\scripts\Show-Portfolio.ps1 -Clipboard
#>
[CmdletBinding(DefaultParameterSetName='Lookup')]
param(
    [Parameter(ParameterSetName='Lookup', Position=0)]
    [Alias('Id')][string]$PortfolioId,
    [Parameter(ParameterSetName='Lookup')][string]$PersonId,
    [Parameter(ParameterSetName='Lookup')][string]$Language,
    [Parameter(ParameterSetName='Lookup')][ValidateRange(1,2147483647)][int]$Version,
    [Parameter(ParameterSetName='Lookup')][string]$SortKey,
    [Parameter(ParameterSetName='Lookup')]
    [ValidateSet('Local','Development','Beta','Staging','Prod')][string]$Environment = 'Local',
    [Parameter(ParameterSetName='Lookup')][string]$Profile,
    [Parameter(ParameterSetName='Clipboard', Mandatory)][switch]$Clipboard,
    [Parameter(ParameterSetName='File', Mandatory)][string]$Path
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'PortfolioInspector/PortfolioInspector.csproj'
$run = @('run','--project',$project,'--configuration','Release','--no-launch-profile','-v:q','--')

if ($Clipboard -or $Path) {
    if ($Clipboard) { $json = Get-Clipboard -Raw }
    else { $json = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 }
    if ([string]::IsNullOrWhiteSpace($json)) { throw 'Expected a JSON record or Payload.' }
    # Pass JSON via stdin so copied data never appears on the command line.
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $json | & dotnet @run decode
} else {
    if ([bool]$PortfolioId -eq [bool]$PersonId) { throw 'Specify either a portfolio ID or -PersonId.' }
    if (([int][bool]$Language + [int][bool]$Version + [int][bool]$SortKey) -gt 1) {
        throw 'Choose one of -Language, -Version or -SortKey.'
    }
    if ($Environment -eq 'Local' -and $Profile) { throw 'Select an AWS environment when using -Profile.' }
    if ($Language) { $SortKey = "L#$Language" }
    elseif ($Version) { $SortKey = 'V#{0:D10}' -f $Version }
    elseif (!$SortKey) { $SortKey = 'META' }
    $key = if ($PersonId) { "PERSON#$PersonId" } else { "P#$PortfolioId" }
    $lookup = @('get',$Environment,$key,$SortKey)
    if ($Profile) { $lookup += $Profile }
    & dotnet @run @lookup
}
if ($LASTEXITCODE -ne 0) { throw 'Portfolio inspection failed. See the error above.' }
