@{
    Schema = 1
    HostStripPatterns = @(
        'Fufucode.Core.*'
        'Fufucode.Fumo.*'
        'FuFuReFS.*'
        'Jint.*'
        'Acornima.*'
        'Lua.dll'
        'Microsoft.CodeAnalysis.*'
        'Fufucode.App.*'
        'Fufucode.App.Abstractions.*'
        'Fufucode.App.ExtensionUi.*'
        'Fufucode.Cli.*'
        'Avalonia.*'
        'CommunityToolkit.Mvvm.*'
        'Microsoft.Web.WebView2.*'
        'Microsoft.Data.Sqlite.*'
        'SQLitePCLRaw.*'
    )
    Plugins = @(
        @{
            Id = 'chat.interactive-ui'
            Project = 'ext/interactive-ui/Fufucode.Extensions.InteractiveUI.csproj'
            Dll = 'Fufucode.Extensions.InteractiveUI.dll'
            StageSubdir = 'ext/chat.interactive-ui'
            BundledInNativeSetup = $true
            AlsoDistZip = $false
            Keep = @()
        }
        @{
            Id = 'performance.monitor'
            Project = 'ext/performance-monitor/Core/Fufucode.Extensions.PerformanceMonitor.csproj'
            ExtraProjects = @('ext/performance-monitor/Avalonia/Fufucode.Extensions.PerformanceMonitor.Avalonia.csproj')
            Dll = 'Fufucode.Extensions.PerformanceMonitor.dll'
            ExtraDlls = @('Fufucode.Extensions.PerformanceMonitor.Avalonia.dll')
            StageSubdir = 'ext/performance.monitor'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @(
                'Fufucode.Extensions.PerformanceMonitor.Avalonia.dll'
                'Fufucode.Extensions.PerformanceMonitor.Avalonia.pdb'
                'Fufucode.Extensions.PerformanceMonitor.Avalonia.deps.json'
            )
        }
        @{
            Id = 'agent.browser-use'
            Project = 'ext/browser-use/Fufucode.Extensions.BrowserUse.csproj'
            Dll = 'Fufucode.Extensions.BrowserUse.dll'
            StageSubdir = 'ext/agent.browser-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.computer-use'
            Project = 'ext/computer-use/Fufucode.Extensions.ComputerUse.csproj'
            Dll = 'Fufucode.Extensions.ComputerUse.dll'
            StageSubdir = 'ext/agent.computer-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.terminal'
            Project = 'ext/terminal/Fufucode.Extensions.Terminal.csproj'
            Dll = 'Fufucode.Extensions.Terminal.dll'
            StageSubdir = 'ext/workspace.terminal'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'automation.cron'
            Project = 'ext/cron/Fufucode.Extensions.CronSchedules.csproj'
            Dll = 'Fufucode.Extensions.CronSchedules.dll'
            StageSubdir = 'ext/automation.cron'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.layerfs'
            Project = 'ext/layerfs/Core/Fufucode.Extensions.LayerFs.csproj'
            ExtraProjects = @('ext/layerfs/Avalonia/Fufucode.Extensions.LayerFs.Avalonia.csproj')
            Dll = 'Fufucode.Extensions.LayerFs.dll'
            ExtraDlls = @('Fufucode.Extensions.LayerFs.Avalonia.dll')
            StageSubdir = 'ext/workspace.layerfs'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'Fufucode.Extensions.LayerFs.Avalonia.dll'
                'Fufucode.Extensions.LayerFs.Avalonia.pdb'
                'Fufucode.Extensions.LayerFs.Avalonia.deps.json'
            )
        }
        @{
            Id = 'tool.sketch'
            Project = 'ext/sketch/Fufucode.Extensions.Sketch.csproj'
            Dll = 'Fufucode.Extensions.Sketch.dll'
            StageSubdir = 'ext/tool.sketch'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.memory'
            Project = 'ext/memory/Fufucode.Extensions.Memory.csproj'
            Dll = 'Fufucode.Extensions.Memory.dll'
            StageSubdir = 'ext/tool.memory'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'service.speech-synthesis'
            Project = 'ext/speech/Fufucode.Extensions.Speech.csproj'
            Dll = 'Fufucode.Extensions.Speech.dll'
            StageSubdir = 'ext/service.speech-synthesis'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.plantuml'
            Project = 'ext/diagram-plantuml/Fufucode.Extensions.DiagramPlantUml.csproj'
            Dll = 'Fufucode.Extensions.DiagramPlantUml.dll'
            StageSubdir = 'ext/diagram.plantuml'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.drawio'
            Project = 'ext/diagram-drawio/Fufucode.Extensions.DiagramDrawio.csproj'
            Dll = 'Fufucode.Extensions.DiagramDrawio.dll'
            StageSubdir = 'ext/diagram.drawio'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.seep-reverse-lab'
            Project = 'ext/reverse-lab/Fufucode.Extensions.ReverseLab.csproj'
            Dll = 'Fufucode.Extensions.ReverseLab.dll'
            StageSubdir = 'ext/tool.seep-reverse-lab'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.headless-ui'
            Project = 'ext/headless-ui/Fufucode.HeadlessUi.csproj'
            Dll = 'Fufucode.HeadlessUi.dll'
            HostProgram = $true
            StageSubdir = 'ext/tool.headless-ui'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'Fufucode.HeadlessUi.exe'
                'Fufucode.HeadlessUi'
                'Fufucode.HeadlessUi.runtimeconfig.json'
                'Avalonia.Headless.dll'
            )
        }
        @{
            Id = 'preview.enhanced'
            Project = 'ext/enhanced-preview.local/Fufucode.Extensions.EnhancedPreview.csproj'
            Dll = 'Fufucode.Extensions.EnhancedPreview.dll'
            StageSubdir = 'ext/preview.enhanced'
            BundledInNativeSetup = $false
            AlsoDistZip = $false
            LocalOnly = $true
            Keep = @()
        }
    )
}
