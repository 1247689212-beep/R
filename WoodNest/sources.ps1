$files = 'Parts.cs', 'Nesting.cs', 'Plugin.cs', 'Wizard.cs', 'FlatBoards.cs', 'BentBoards.cs', 'NestInput.cs', 'MachiningCurves.cs', 'BoardSections.cs', 'PartNumbers.cs', 'NativeWorker.cs'
$files | ForEach-Object { Join-Path $PSScriptRoot $_ }
'LaserCurves.cs', 'LaserExport.cs', 'NativeDwgScheme.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Modules\WoodFillet') -Filter '*.cs' -File | ForEach-Object FullName
$node = Join-Path $PSScriptRoot '..\WoodDieNode'
'Plugin.cs', 'Drawing.cs', 'Placement.cs', 'ReferencePart.cs', 'Outlines.cs', 'OutlineFeatures.cs',
    'BalancedOutline.cs', 'LayoutSpacing.cs', 'LongStrip.cs', 'UncutHighlight.cs', 'ManufacturingPlacement.cs' | ForEach-Object { Join-Path $node $_ }
