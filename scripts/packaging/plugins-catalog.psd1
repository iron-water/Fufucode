@{
    Schema = 1
    HostStripPatterns = @(
        'Fufucode.Core.*'
        'Fufucode.Fumo.*'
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
            Id = 'workspace.browser'
            Project = 'ext/browser/Fufucode.Extensions.Browser.csproj'
            Dll = 'Fufucode.Extensions.Browser.dll'
            StageSubdir = 'ext/workspace.browser'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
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
            Id = 'workspace.subagents'
            Project = 'ext/subagents/Fufucode.Extensions.Subagents.csproj'
            Dll = 'Fufucode.Extensions.Subagents.dll'
            StageSubdir = 'ext/workspace.subagents'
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
            Id = 'skin.aero'
            Project = 'ext/skin-aero/Fufucode.Extensions.AeroSkin.csproj'
            Dll = 'Fufucode.Extensions.AeroSkin.dll'
            StageSubdir = 'ext/skin.aero'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.metro'
            Project = 'ext/skin-metro/Fufucode.Extensions.SkinMetro.csproj'
            Dll = 'Fufucode.Extensions.SkinMetro.dll'
            StageSubdir = 'ext/skin.metro'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.material3'
            Project = 'ext/skin-material3/Fufucode.Extensions.SkinMaterial3.csproj'
            Dll = 'Fufucode.Extensions.SkinMaterial3.dll'
            StageSubdir = 'ext/skin.material3'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.luna'
            Project = 'ext/skin-luna/Fufucode.Extensions.SkinLuna.csproj'
            Dll = 'Fufucode.Extensions.SkinLuna.dll'
            StageSubdir = 'ext/skin.luna'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.liquidglass'
            Project = 'ext/skin-liquid-glass/Fufucode.Extensions.SkinLiquidGlass.csproj'
            Dll = 'Fufucode.Extensions.SkinLiquidGlass.dll'
            StageSubdir = 'ext/skin.liquidglass'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.library'
            Project = 'ext/library/Fufucode.Extensions.Library.csproj'
            Dll = 'Fufucode.Extensions.Library.dll'
            StageSubdir = 'ext/workspace.library'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.local-review'
            Project = 'ext/local-review/Fufucode.Extensions.LocalReview.csproj'
            Dll = 'Fufucode.Extensions.LocalReview.dll'
            StageSubdir = 'ext/workspace.local-review'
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
            Id = 'sandbox.nvx'
            Project = 'ext/sandbox-nvx/Fufucode.Extensions.Nvx.csproj'
            Dll = 'Fufucode.Extensions.Nvx.dll'
            StageSubdir = 'ext/sandbox.nvx'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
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
            Id = 'backend.pi'
            Project = 'ext/backend-pi/Fufucode.Extensions.Pi.csproj'
            Dll = 'Fufucode.Extensions.Pi.dll'
            StageSubdir = 'ext/backend.pi'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
            CopySubdirs = @('bridge')
        }
        @{
            Id = 'backend.omp'
            Project = 'ext/backend-omp/Fufucode.Extensions.Omp.csproj'
            Dll = 'Fufucode.Extensions.Omp.dll'
            StageSubdir = 'ext/backend.omp'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            # OMP 与 Pi 共用同一套 RPC 实现，backend.omp 的载荷里必须保留 Fufucode.Extensions.Pi.dll。
            Keep = @('Fufucode.Extensions.Pi.dll', 'Fufucode.Extensions.Pi.pdb')
        }
        @{
            Id = 'backend.claude'
            Project = 'ext/backend-claude/Fufucode.Extensions.Claude.csproj'
            Dll = 'Fufucode.Extensions.Claude.dll'
            StageSubdir = 'ext/backend.claude'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.codex'
            Project = 'ext/backend-codex/Fufucode.Extensions.Codex.csproj'
            Dll = 'Fufucode.Extensions.Codex.dll'
            StageSubdir = 'ext/backend.codex'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.dsh'
            Project = 'ext/backend-dsh/Fufucode.Extensions.Dsh.csproj'
            Dll = 'Fufucode.Extensions.Dsh.dll'
            StageSubdir = 'ext/backend.dsh'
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
            Id = 'preview.enhanced'
            Project = 'ext/enhanced-preview.local/Fufucode.Extensions.EnhancedPreview.csproj'
            Dll = 'Fufucode.Extensions.EnhancedPreview.dll'
            StageSubdir = 'ext/preview.enhanced'
            BundledInNativeSetup = $false
            AlsoDistZip = $false
            LocalOnly = $true
            RidPublish = $true
            Keep = @()
        }
    )
}
