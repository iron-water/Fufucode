@{
    Schema = 1
    HostStripPatterns = @(
        'Fufucode.Core.*'
        'Fufucode.Fumo.*'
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
            Project = 'src/Fufucode.Plugins.InteractiveUI/Fufucode.Plugins.InteractiveUI.csproj'
            Dll = 'Fufucode.Plugins.InteractiveUI.dll'
            StageSubdir = 'plugins/chat.interactive-ui'
            BundledInNativeSetup = $true
            AlsoDistZip = $false
            Keep = @()
        }
        @{
            Id = 'performance.monitor'
            Project = 'src/Fufucode.Plugins.PerformanceMonitor/Fufucode.Plugins.PerformanceMonitor.csproj'
            Dll = 'Fufucode.Plugins.PerformanceMonitor.dll'
            StageSubdir = 'plugins-dist/performance.monitor'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.browser'
            Project = 'src/Fufucode.Web/BrowserPlugin/Fufucode.Plugins.Browser.csproj'
            Dll = 'Fufucode.Plugins.Browser.dll'
            StageSubdir = 'plugins-dist/workspace.browser'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.browser-use'
            Project = 'src/Fufucode.Plugins.BrowserUse/Fufucode.Plugins.BrowserUse.csproj'
            Dll = 'Fufucode.Plugins.BrowserUse.dll'
            StageSubdir = 'plugins-dist/agent.browser-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.computer-use'
            Project = 'src/Fufucode.Plugins.ComputerUse/Fufucode.Plugins.ComputerUse.csproj'
            Dll = 'Fufucode.Plugins.ComputerUse.dll'
            StageSubdir = 'plugins-dist/agent.computer-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.terminal'
            Project = 'src/Fufucode.Plugins.Terminal/Fufucode.Plugins.Terminal.csproj'
            Dll = 'Fufucode.Plugins.Terminal.dll'
            StageSubdir = 'plugins-dist/workspace.terminal'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.subagents'
            Project = 'src/Fufucode.Plugins.Subagents/Fufucode.Plugins.Subagents.csproj'
            Dll = 'Fufucode.Plugins.Subagents.dll'
            StageSubdir = 'plugins-dist/workspace.subagents'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'automation.cron'
            Project = 'src/Fufucode.Plugins.CronSchedules/Fufucode.Plugins.CronSchedules.csproj'
            Dll = 'Fufucode.Plugins.CronSchedules.dll'
            StageSubdir = 'plugins-dist/automation.cron'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.aero'
            Project = 'src/Fufucode.Plugins.AeroSkin/Fufucode.Plugins.AeroSkin.csproj'
            Dll = 'Fufucode.Plugins.AeroSkin.dll'
            StageSubdir = 'plugins-dist/skin.aero'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.metro'
            Project = 'src/Fufucode.Plugins.SkinMetro/Fufucode.Plugins.SkinMetro.csproj'
            Dll = 'Fufucode.Plugins.SkinMetro.dll'
            StageSubdir = 'plugins-dist/skin.metro'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.material3'
            Project = 'src/Fufucode.Plugins.SkinMaterial3/Fufucode.Plugins.SkinMaterial3.csproj'
            Dll = 'Fufucode.Plugins.SkinMaterial3.dll'
            StageSubdir = 'plugins-dist/skin.material3'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.luna'
            Project = 'src/Fufucode.Plugins.SkinLuna/Fufucode.Plugins.SkinLuna.csproj'
            Dll = 'Fufucode.Plugins.SkinLuna.dll'
            StageSubdir = 'plugins-dist/skin.luna'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'skin.liquidglass'
            Project = 'src/Fufucode.Plugins.SkinLiquidGlass/Fufucode.Plugins.SkinLiquidGlass.csproj'
            Dll = 'Fufucode.Plugins.SkinLiquidGlass.dll'
            StageSubdir = 'plugins-dist/skin.liquidglass'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.library'
            Project = 'src/Fufucode.Plugins.Library/Fufucode.Plugins.Library.csproj'
            Dll = 'Fufucode.Plugins.Library.dll'
            StageSubdir = 'plugins-dist/workspace.library'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.local-review'
            Project = 'src/Fufucode.Plugins.LocalReview/Fufucode.Plugins.LocalReview.csproj'
            Dll = 'Fufucode.Plugins.LocalReview.dll'
            StageSubdir = 'plugins-dist/workspace.local-review'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.layerfs'
            Project = 'src/Fufucode.Plugins.LayerFs/Fufucode.Plugins.LayerFs.csproj'
            Dll = 'Fufucode.Plugins.LayerFs.dll'
            StageSubdir = 'plugins-dist/workspace.layerfs'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sandbox.nvx'
            Project = 'src/Fufucode.Plugins.Nvx/Fufucode.Plugins.Nvx.csproj'
            Dll = 'Fufucode.Plugins.Nvx.dll'
            StageSubdir = 'plugins-dist/sandbox.nvx'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.sketch'
            Project = 'src/Fufucode.Plugins.Sketch/Fufucode.Plugins.Sketch.csproj'
            Dll = 'Fufucode.Plugins.Sketch.dll'
            StageSubdir = 'plugins-dist/tool.sketch'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.memory'
            Project = 'src/Fufucode.Plugins.Memory/Fufucode.Plugins.Memory.csproj'
            Dll = 'Fufucode.Plugins.Memory.dll'
            StageSubdir = 'plugins-dist/tool.memory'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'service.speech-synthesis'
            Project = 'src/Fufucode.Plugins.Speech/Fufucode.Plugins.Speech.csproj'
            Dll = 'Fufucode.Plugins.Speech.dll'
            StageSubdir = 'plugins-dist/service.speech-synthesis'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.pi'
            Project = 'src/Fufucode.Plugins.Pi/Fufucode.Plugins.Pi.csproj'
            Dll = 'Fufucode.Plugins.Pi.dll'
            StageSubdir = 'plugins-dist/backend.pi'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.omp'
            Project = 'src/Fufucode.Plugins.Omp/Fufucode.Plugins.Omp.csproj'
            Dll = 'Fufucode.Plugins.Omp.dll'
            StageSubdir = 'plugins-dist/backend.omp'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            # OMP 与 Pi 共用同一套 RPC 实现，backend.omp 的载荷里必须保留 Fufucode.Plugins.Pi.dll。
            Keep = @('Fufucode.Plugins.Pi.dll', 'Fufucode.Plugins.Pi.pdb')
        }
        @{
            Id = 'backend.claude'
            Project = 'src/Fufucode.Plugins.Claude/Fufucode.Plugins.Claude.csproj'
            Dll = 'Fufucode.Plugins.Claude.dll'
            StageSubdir = 'plugins-dist/backend.claude'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.codex'
            Project = 'src/Fufucode.Plugins.Codex/Fufucode.Plugins.Codex.csproj'
            Dll = 'Fufucode.Plugins.Codex.dll'
            StageSubdir = 'plugins-dist/backend.codex'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'backend.dsh'
            Project = 'src/Fufucode.Plugins.Dsh/Fufucode.Plugins.Dsh.csproj'
            Dll = 'Fufucode.Plugins.Dsh.dll'
            StageSubdir = 'plugins-dist/backend.dsh'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'preview.enhanced'
            Project = 'src/Fufucode.Plugins.EnhancedPreview.local/Fufucode.Plugins.EnhancedPreview.csproj'
            Dll = 'Fufucode.Plugins.EnhancedPreview.dll'
            StageSubdir = 'plugins-dist/preview.enhanced'
            BundledInNativeSetup = $false
            AlsoDistZip = $false
            LocalOnly = $true
            RidPublish = $true
            Keep = @()
        }
    )
}
