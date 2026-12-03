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
        'Fufucode.App.PluginUi.*'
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
            Project = 'ext/interactive-ui/Fufucode.Plugins.InteractiveUI.csproj'
            Dll = 'Fufucode.Plugins.InteractiveUI.dll'
            StageSubdir = 'ext/chat.interactive-ui'
            BundledInNativeSetup = $true
            AlsoDistZip = $false
            Keep = @()
        }
        @{
            Id = 'performance.monitor'
            Project = 'ext/performance-monitor/Core/Fufucode.Plugins.PerformanceMonitor.csproj'
            ExtraProjects = @('ext/performance-monitor/Avalonia/Fufucode.Plugins.PerformanceMonitor.Avalonia.csproj')
            Dll = 'Fufucode.Plugins.PerformanceMonitor.dll'
            ExtraDlls = @('Fufucode.Plugins.PerformanceMonitor.Avalonia.dll')
            StageSubdir = 'ext/performance.monitor'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @(
                'Fufucode.Plugins.PerformanceMonitor.Avalonia.dll'
                'Fufucode.Plugins.PerformanceMonitor.Avalonia.pdb'
                'Fufucode.Plugins.PerformanceMonitor.Avalonia.deps.json'
            )
        }
        @{
            Id = 'workspace.browser'
            Project = 'ext/browser/Fufucode.Plugins.Browser.csproj'
            Dll = 'Fufucode.Plugins.Browser.dll'
            StageSubdir = 'ext/workspace.browser'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.browser-use'
            Project = 'ext/browser-use/Fufucode.Plugins.BrowserUse.csproj'
            Dll = 'Fufucode.Plugins.BrowserUse.dll'
            StageSubdir = 'ext/agent.browser-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.computer-use'
            Project = 'ext/computer-use/Fufucode.Plugins.ComputerUse.csproj'
            Dll = 'Fufucode.Plugins.ComputerUse.dll'
            StageSubdir = 'ext/agent.computer-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.terminal'
            Project = 'ext/terminal/Fufucode.Plugins.Terminal.csproj'
            Dll = 'Fufucode.Plugins.Terminal.dll'
            StageSubdir = 'ext/workspace.terminal'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.subagents'
            Project = 'ext/subagents/Fufucode.Plugins.Subagents.csproj'
            Dll = 'Fufucode.Plugins.Subagents.dll'
            StageSubdir = 'ext/workspace.subagents'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'automation.cron'
            Project = 'ext/cron/Fufucode.Plugins.CronSchedules.csproj'
            Dll = 'Fufucode.Plugins.CronSchedules.dll'
            StageSubdir = 'ext/automation.cron'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.aero'
            Project = 'ext/skin-aero/Fufucode.Plugins.AeroSkin.csproj'
            Dll = 'Fufucode.Plugins.AeroSkin.dll'
            StageSubdir = 'ext/skin.aero'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.metro'
            Project = 'ext/skin-metro/Fufucode.Plugins.SkinMetro.csproj'
            Dll = 'Fufucode.Plugins.SkinMetro.dll'
            StageSubdir = 'ext/skin.metro'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.material3'
            Project = 'ext/skin-material3/Fufucode.Plugins.SkinMaterial3.csproj'
            Dll = 'Fufucode.Plugins.SkinMaterial3.dll'
            StageSubdir = 'ext/skin.material3'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.luna'
            Project = 'ext/skin-luna/Fufucode.Plugins.SkinLuna.csproj'
            Dll = 'Fufucode.Plugins.SkinLuna.dll'
            StageSubdir = 'ext/skin.luna'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.liquidglass'
            Project = 'ext/skin-liquid-glass/Fufucode.Plugins.SkinLiquidGlass.csproj'
            Dll = 'Fufucode.Plugins.SkinLiquidGlass.dll'
            StageSubdir = 'ext/skin.liquidglass'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.library'
            Project = 'ext/library/Fufucode.Plugins.Library.csproj'
            Dll = 'Fufucode.Plugins.Library.dll'
            StageSubdir = 'ext/workspace.library'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.local-review'
            Project = 'ext/local-review/Fufucode.Plugins.LocalReview.csproj'
            Dll = 'Fufucode.Plugins.LocalReview.dll'
            StageSubdir = 'ext/workspace.local-review'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.layerfs'
            Project = 'ext/layerfs/Core/Fufucode.Plugins.LayerFs.csproj'
            ExtraProjects = @('ext/layerfs/Avalonia/Fufucode.Plugins.LayerFs.Avalonia.csproj')
            Dll = 'Fufucode.Plugins.LayerFs.dll'
            ExtraDlls = @('Fufucode.Plugins.LayerFs.Avalonia.dll')
            StageSubdir = 'ext/workspace.layerfs'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'Fufucode.Plugins.LayerFs.Avalonia.dll'
                'Fufucode.Plugins.LayerFs.Avalonia.pdb'
                'Fufucode.Plugins.LayerFs.Avalonia.deps.json'
            )
        }
        @{
            Id = 'sandbox.nvx'
            Project = 'ext/sandbox-nvx/Fufucode.Plugins.Nvx.csproj'
            Dll = 'Fufucode.Plugins.Nvx.dll'
            StageSubdir = 'ext/sandbox.nvx'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.sketch'
            Project = 'ext/sketch/Fufucode.Plugins.Sketch.csproj'
            Dll = 'Fufucode.Plugins.Sketch.dll'
            StageSubdir = 'ext/tool.sketch'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.memory'
            Project = 'ext/memory/Fufucode.Plugins.Memory.csproj'
            Dll = 'Fufucode.Plugins.Memory.dll'
            StageSubdir = 'ext/tool.memory'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'service.speech-synthesis'
            Project = 'ext/speech/Fufucode.Plugins.Speech.csproj'
            Dll = 'Fufucode.Plugins.Speech.dll'
            StageSubdir = 'ext/service.speech-synthesis'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.pi'
            Project = 'ext/backend-pi/Fufucode.Plugins.Pi.csproj'
            Dll = 'Fufucode.Plugins.Pi.dll'
            StageSubdir = 'ext/backend.pi'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
            CopySubdirs = @('bridge')
        }
        @{
            Id = 'backend.omp'
            Project = 'ext/backend-omp/Fufucode.Plugins.Omp.csproj'
            Dll = 'Fufucode.Plugins.Omp.dll'
            StageSubdir = 'ext/backend.omp'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            # OMP 与 Pi 共用同一套 RPC 实现，backend.omp 的载荷里必须保留 Fufucode.Plugins.Pi.dll。
            Keep = @('Fufucode.Plugins.Pi.dll', 'Fufucode.Plugins.Pi.pdb')
        }
        @{
            Id = 'backend.claude'
            Project = 'ext/backend-claude/Fufucode.Plugins.Claude.csproj'
            Dll = 'Fufucode.Plugins.Claude.dll'
            StageSubdir = 'ext/backend.claude'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.codex'
            Project = 'ext/backend-codex/Fufucode.Plugins.Codex.csproj'
            Dll = 'Fufucode.Plugins.Codex.dll'
            StageSubdir = 'ext/backend.codex'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.dsh'
            Project = 'ext/backend-dsh/Fufucode.Plugins.Dsh.csproj'
            Dll = 'Fufucode.Plugins.Dsh.dll'
            StageSubdir = 'ext/backend.dsh'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.plantuml'
            Project = 'ext/diagram-plantuml/Fufucode.Plugins.DiagramPlantUml.csproj'
            Dll = 'Fufucode.Plugins.DiagramPlantUml.dll'
            StageSubdir = 'ext/diagram.plantuml'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.drawio'
            Project = 'ext/diagram-drawio/Fufucode.Plugins.DiagramDrawio.csproj'
            Dll = 'Fufucode.Plugins.DiagramDrawio.dll'
            StageSubdir = 'ext/diagram.drawio'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'preview.enhanced'
            Project = 'ext/enhanced-preview.local/Fufucode.Plugins.EnhancedPreview.csproj'
            Dll = 'Fufucode.Plugins.EnhancedPreview.dll'
            StageSubdir = 'ext/preview.enhanced'
            BundledInNativeSetup = $false
            AlsoDistZip = $false
            LocalOnly = $true
            RidPublish = $true
            Keep = @()
        }
    )
}
