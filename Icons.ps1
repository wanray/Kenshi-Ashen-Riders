using namespace System.Windows
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore
[void][IO.Directory]::CreateDirectory($Path)
function New-MountBrush([string]$Hex) {
    [SolidColorBrush]::new([ColorConverter]::ConvertFromString($Hex))
}
# Bull's head in profile, with a large direction arrow.
$bull = 'M6 36L9 29L7 22L5 20Q2 17 4 11Q6 16 11 15L15 14L18 8L19 15L23 16Q27 14 27 9Q32 17 24 21L23 24L28 30L26 34L21 34L17 31L20 39L4 39Z M17 22L21 22L20 25L17 24Z'
$arrows = @{
    cancel = @('#FF9976','M28 17L31 14L36 20L41 14L44 17L39 24L44 31L41 34L36 28L31 34L28 31L33 24Z')
    mount = @('#97E9BC','M28 20L36 8L44 20H39V37H33V20Z')
    dismount = @('#FFB36C','M28 28L36 40L44 28H39V11H33V28Z')
}
foreach ($key in $arrows.Keys) {
    $visual = [DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $dc.PushTransform([ScaleTransform]::new(2,2))
    $dc.DrawRoundedRectangle((New-MountBrush '#211E1B'),[Pen]::new((New-MountBrush '#B7A181'),1.8),[Rect]::new(1,1,46,46),8,8)
    $dc.DrawGeometry((New-MountBrush '#FFE8B9'),$null,[Geometry]::Parse($bull))
    $dc.DrawGeometry((New-MountBrush $arrows[$key][0]),$null,[Geometry]::Parse($arrows[$key][1]))
    $dc.Pop()
    $dc.Close()
    $bitmap = [RenderTargetBitmap]::new(96,96,96,96,[PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [PngBitmapEncoder]::new()
    $encoder.Frames.Add([BitmapFrame]::Create($bitmap))
    $stream = [IO.File]::Create((Join-Path $Path "$key.png"))
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}
