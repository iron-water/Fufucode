// 隔离存档：随可选后端移出的测试代码（2026-12-09），不参与编译。

    // ── 真实 Pi 集成（--realpi）：连接与桥接探针、真实查询经真实 UI 显示、
    //    无凭据提交的终态收敛、停止链路证据、关闭重开的会话恢复。
    //    全程使用隔离的临时应用数据目录与临时项目目录，不触碰用户 LocalApplicationData。 ──
    private static async Task TestRealPiIntegrationAsync()
    {
        Console.WriteLine("[真实 Pi 集成]");
        string node;
        string cli;
        try
        {
            (node, cli) = RealSessionBootstrap.ResolveRuntime(
                new AppOptions(AppSessionMode.Real, null, null, null, null));
        }
        catch (FileNotFoundException ex)
        {
            Console.WriteLine("  SKIP: " + ex.Message);
            return;
        }

        // W1-a 关于页：真实运行时下 Pi/Node 版本探测（不启动 node 进程）。
        var piVersion = DiagnosticsSummary.ResolvePiVersion(cli);
        var nodeVersion = DiagnosticsSummary.ResolveNodeVersion(node);
        if (piVersion == "0.87.1" && nodeVersion == "24.15.0")
        {
            Pass($"关于页版本探测：Pi={piVersion} Node={nodeVersion}");
        }
        else
        {
            Fail($"关于页版本探测不符：Pi={piVersion} Node={nodeVersion}");
        }

        var root = Path.Combine(Path.GetTempPath(), "fufucode-realpi-" + Guid.NewGuid().ToString("N")[..8]);
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(project);
        var layout = new AppDataLayout(Path.Combine(root, "appdata"));
        var manager = new PersistentSessionManager(node, cli, layout);

        try
        {
            var session = await manager.CreateAsync(project);
            var chat = session.Chat;

            if (chat.Connection == SessionConnection.Connected)
            {
                Pass("真实 Pi 子进程已连接（get_state 有效响应）");
            }
            else
            {
                Fail($"真实 Pi 未连接：{chat.Connection}");
                return;
            }

            if (chat is IExtensionUiSession extensionUi)
            {
                if (extensionUi.ApprovalAvailability == ApprovalAvailability.Verified)
                {
                    Pass("审批桥接探针 Verified（fufucode-bridge.status 已注册）");
                }
                else
                {
                    Fail("审批桥接未验证：" + extensionUi.ApprovalDiagnostic);
                }
            }
            else
            {
                Fail("真实会话未实现 IExtensionUiSession");
            }

            // 真实查询经真实 UI（状态栏视图模型）显示
            var statusBar = new StatusBarViewModel(chat);
            await DrainUiQueueAsync();
            if (statusBar.ConnectionText == "已连接")
            {
                Pass("状态栏显示真实连接状态");
            }
            else
            {
                Fail($"状态栏连接文本异常：{statusBar.ConnectionText}");
            }
            Console.WriteLine($"  信息：模型文本=\"{statusBar.ModelText}\" 审批文本=\"{statusBar.ApprovalText}\"");

            // 时间线接真实会话；新会话历史为空
            var clipboard = new RecordingClipboardService();
            var timeline = new TimelineViewModel(chat, SynchronousRefreshScheduler.Instance, clipboard);
            timeline.LoadHistory(MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, chat.CurrentModel));
            if (timeline.Entries.Count == 0)
            {
                Pass("新会话历史为空，时间线初始无条目");
            }
            else
            {
                Fail($"新会话时间线应为空，实际 {timeline.Entries.Count} 条");
            }

            // 无凭据提交：要么被拒绝（显式报告+草稿回填），要么运行收敛到失败终态；
            // 两条路径都不得留下永久"处理中"（计划 M2 完成条件）。
            var input = new InputViewModel(chat);
            SessionUiWiring.AttachExtensionUi(chat, timeline, input, statusBar);
            string? sendFailure = null;
            input.OperationFailed += message => sendFailure = message;
            input.DraftText = "你好";
            input.SendCommand.Execute(null);

            var reachedTerminal = await WaitForRealTerminalAsync(chat, () => sendFailure is not null);
            if (sendFailure is not null)
            {
                Pass($"无凭据提交未被接受并显式报告（{sendFailure}）");
                if (input.DraftText == "你好")
                {
                    Pass("发送失败后草稿已回填");
                }
                else
                {
                    Fail($"发送失败后草稿未回填：\"{input.DraftText}\"");
                }
            }
            else if (reachedTerminal)
            {
                if (chat.Activity == SessionActivity.Idle && chat.LastOutcome is not null)
                {
                    Pass($"无凭据运行收敛到终态 {chat.LastOutcome}，未留下永久处理中");
                }
                else
                {
                    Fail($"终态异常：Activity={chat.Activity} Outcome={chat.LastOutcome}");
                }

                await DrainUiQueueAsync();
                if (timeline.Entries.OfType<ErrorEntryViewModel>().Any())
                {
                    Pass("失败运行产生错误条目");
                }
                else
                {
                    Console.WriteLine("  信息：无错误条目（Outcome=" + chat.LastOutcome + "）");
                }
            }
            else
            {
                Fail("等待运行终态超时（90s）");
            }

            // 扩展命令（无需模型凭据）：handled 命令不永久等待运行结束（验证 P07），
            // 桥接 status 命令发出的 notify 应经占位链路显示为界面提示。
            string? commandFailure = null;
            input.OperationFailed += message => commandFailure ??= message;
            input.DraftText = "/fufucode-bridge.status";
            input.SendCommand.Execute(null);

            var sawRunning = false;
            var commandDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < commandDeadline && commandFailure is null)
            {
                if (chat.Activity != SessionActivity.Idle)
                {
                    sawRunning = true;
                }

                var noticeArrived = NoticeHub.Shared.History.Any(notice =>
                    notice.Text.Contains("fufucode-bridge", StringComparison.Ordinal));
                if (noticeArrived || (sawRunning && chat.Activity == SessionActivity.Idle))
                {
                    break;
                }

                await Task.Delay(50);
            }

            await DrainUiQueueAsync();
            if (commandFailure is not null)
            {
                Fail("扩展命令提交失败：" + commandFailure);
            }
            else
            {
                Pass("扩展命令经真实 UI 链路完成，未永久等待运行结束（P07）");
            }

            var notices = NoticeHub.Shared.History
                .Where(notice => notice.Text.Contains("fufucode-bridge", StringComparison.Ordinal))
                .ToArray();
            if (notices.Length > 0)
            {
                Pass("扩展 notify 经通知接线显示：" + notices[0].Text);
            }
            else
            {
                Fail("未观察到扩展 notify 的显示");
            }

            // 停止链路：真实 Pi 的 clear_queue+abort（审查 P1-3 关注的响应形状取证）
            try
            {
                await chat.StopAsync();
                Pass("真实 Pi 停止链路（clear_queue+abort）完成");
            }
            catch (Exception ex)
            {
                Console.WriteLine("  信息：空闲停止抛异常（如实记录，交轨道 A 核实 P1-3）："
                                  + ex.GetBaseException().Message);
            }

            // 关闭并重开：会话恢复，历史树可读
            var sessionId = session.Session.Id;
            var transcriptBefore = session.History.CurrentBranchMessages.Count;
            await session.DisposeAsync();

            var resumed = await manager.ResumeAsync(sessionId);
            if (resumed.Chat.Connection == SessionConnection.Connected)
            {
                Pass("关闭后重开会话恢复连接");
            }
            else
            {
                Fail("恢复会话未连接");
            }

            var restored = MessageBlockMapper.MapTranscript(
                resumed.History.CurrentBranchMessages, resumed.Chat.CurrentModel);
            Console.WriteLine($"  信息：恢复历史消息 {restored.Count} 条（关闭前 {transcriptBefore} 条）");
            if (restored.Count >= transcriptBefore)
            {
                Pass("恢复历史不少于关闭前");
            }
            else
            {
                Fail($"恢复历史变少：{restored.Count} < {transcriptBefore}");
            }

            await resumed.DisposeAsync();

            // 组合根全路径（RealSessionHost.OpenAsync）：缺省恢复最近→按 id 恢复
            var first = await RealSessionHost.OpenAsync(
                new AppOptions(AppSessionMode.Real, project, null, null, null), CancellationToken.None, layout);
            if (first.Chat.Connection == SessionConnection.Connected && first.CurrentTranscript().Count == 0)
            {
                Pass("组合根启动：恢复最近会话并连接（历史 0 条）");
            }
            else
            {
                Fail($"组合根启动异常：Connection={first.Chat.Connection} 历史={first.CurrentTranscript().Count}");
            }

            var firstId = first.Current.Session.Id;
            await first.DisposeAsync();

            var third = await RealSessionHost.OpenAsync(
                new AppOptions(AppSessionMode.Real, project, firstId, null, null), CancellationToken.None, layout);
            if (third.Current.Session.Id == firstId)
            {
                Pass("组合根按 --session 指定 id 恢复");
            }
            else
            {
                Fail($"组合根 --session 恢复异常：id={third.Current.Session.Id}");
            }

            await third.DisposeAsync();

            // M4 会话管理：新建/切换/重命名/按会话隔离草稿（经 RealSessionHost，全程真实 Pi 进程）
            var hostM4 = await RealSessionHost.OpenAsync(
                new AppOptions(AppSessionMode.Real, project, null, null, null), CancellationToken.None, layout);
            var idA = hostM4.Current.Session.Id;
            hostM4.SaveDraft("草稿-A");

            await hostM4.NewSessionAsync();
            var idB = hostM4.Current.Session.Id;
            if (idB != idA && hostM4.Chat.Connection == SessionConnection.Connected)
            {
                Pass("M4：新建会话并切换（新 Pi 进程绑定新会话）");
            }
            else
            {
                Fail($"M4：新建会话异常（idB={idB} idA={idA}）");
            }

            if (string.IsNullOrEmpty(hostM4.LoadDraft()))
            {
                Pass("M4：新会话草稿为空（按会话隔离）");
            }
            else
            {
                Fail("M4：新会话不应带出旧草稿");
            }

            hostM4.SaveDraft("草稿-B");
            await hostM4.SwitchToAsync(idA);
            if (hostM4.Current.Session.Id == idA && hostM4.LoadDraft() == "草稿-A")
            {
                Pass("M4：切换回 A 会话，草稿按会话恢复");
            }
            else
            {
                Fail($"M4：切换/草稿恢复异常（id={hostM4.Current.Session.Id} 草稿={hostM4.LoadDraft()}）");
            }

            await hostM4.RenameCurrentAsync("会话-甲");
            if (hostM4.Sessions.FirstOrDefault(record => record.Id == idA)?.Name == "会话-甲")
            {
                Pass("M4：重命名经 set_session_name 落盘并可在列表读取");
            }
            else
            {
                Fail("M4：重命名未持久化");
            }

            await hostM4.SwitchToAsync(idB);
            if (hostM4.LoadDraft() == "草稿-B" && hostM4.Sessions.Count >= 2)
            {
                Pass("M4：B 会话草稿独立保留，会话列表完整");
            }
            else
            {
                Fail($"M4：B 会话草稿异常（{hostM4.LoadDraft()}）");
            }

            await hostM4.DisposeAsync();

            // F01：项目信任流程（隔离项目含 .pi/settings.json）
            await TestProjectTrustFlowAsync(node, cli);
        }
        catch (Exception ex)
        {
            Fail("真实 Pi 集成异常：" + ex.GetBaseException().Message);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不掩盖测试结果
            }
        }
    }


    // ── F01：项目信任（受保护资源要求显式决定；放弃不落盘；DoNotTrust 也可开会话） ──
    private static async Task TestProjectTrustFlowAsync(string node, string cli)
    {
        Console.WriteLine("[项目信任]");
        var root = Path.Combine(Path.GetTempPath(), "fufucode-trust-" + Guid.NewGuid().ToString("N")[..8]);
        var project = Path.Combine(root, "project");
        Directory.CreateDirectory(Path.Combine(project, ".pi"));
        var settingsPath = Path.Combine(project, ".pi", "settings.json");
        File.WriteAllText(settingsPath, "{}");
        var layout = new AppDataLayout(Path.Combine(root, "appdata"));
        var options = new AppOptions(AppSessionMode.Real, project, null, null, null);
        var manager = new PersistentSessionManager(node, cli, layout);

        try
        {
            // (i) 未作决定时打开被拒，并报告受保护资源清单
            try
            {
                var denied = await RealSessionHost.OpenAsync(options, CancellationToken.None, layout);
                await denied.DisposeAsync();
                Fail("含受保护资源且未决定时 OpenAsync 未抛信任异常");
            }
            catch (ProjectTrustDecisionRequiredException required)
            {
                if (required.Status.ProtectedResources.Any(resource =>
                        Path.GetFullPath(resource).Equals(Path.GetFullPath(settingsPath),
                            StringComparison.OrdinalIgnoreCase)))
                {
                    Pass("OpenAsync 抛出信任要求，ProtectedResources 含 .pi/settings.json");
                }
                else
                {
                    Fail("信任异常缺少 settings.json：" +
                         string.Join(", ", required.Status.ProtectedResources));
                }
            }

            // (ii) 询问后放弃：抛 ProjectTrustDeclinedException，不落盘决定
            var askCount = 0;
            try
            {
                await ProjectTrustFlow.RunAsync(
                    () => RealSessionHost.OpenAsync(options, CancellationToken.None, layout),
                    status =>
                    {
                        askCount++;
                        return Task.FromResult<ProjectTrustDecision?>(null);
                    },
                    (_, _) => Fail("放弃时不应保存决定"));

                Fail("放弃信任决定未抛 ProjectTrustDeclinedException");
            }
            catch (ProjectTrustDeclinedException)
            {
                var decision = manager.GetProjectTrustStatus(project).Decision;
                if (decision is null)
                {
                    Pass("放弃信任决定：不落盘、不重试（ProjectTrustDeclinedException）");
                }
                else
                {
                    Fail($"放弃后决定被落盘：{decision}");
                }
            }

            // (iii) 询问→不信任：恰好询问一次、落盘 DoNotTrust、会话照样连通
            askCount = 0;
            var host = await ProjectTrustFlow.RunAsync(
                () => RealSessionHost.OpenAsync(options, CancellationToken.None, layout),
                status =>
                {
                    askCount++;
                    return Task.FromResult<ProjectTrustDecision?>(ProjectTrustDecision.DoNotTrust);
                },
                (status, decision) => RealSessionHost.SaveTrustDecision(options, status, decision, layout));

            try
            {
                var saved = manager.GetProjectTrustStatus(project).Decision;
                if (host.Chat.Connection == SessionConnection.Connected
                    && askCount == 1 && saved == ProjectTrustDecision.DoNotTrust)
                {
                    Pass("不信任决定落盘且会话连通（ask 恰好一次）");
                }
                else
                {
                    Fail($"信任流程异常：conn={host.Chat.Connection} ask={askCount} saved={saved}");
                }
            }
            finally
            {
                await host.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不掩盖测试结果
            }
        }
    }


    /// <summary>扩展行“移除”改为确认 Flyout：行按钮无直接 Command，确认按钮才执行删除。</summary>
    /// <summary>
    /// realpi：运行中项目切换（先开后放）。A→B 信任放弃保留 A；A→B→A 会话隔离、
    /// 草稿各自保留；最近项目列表顺序正确。
    /// </summary>
    private static async Task TestRealPiProjectSwitchAsync()
    {
        Console.WriteLine("[项目切换 realpi]");
        string node;
        string cli;
        try
        {
            (node, cli) = RealSessionBootstrap.ResolveRuntime(
                new AppOptions(AppSessionMode.Real, null, null, null, null));
        }
        catch (FileNotFoundException ex)
        {
            Console.WriteLine("  SKIP: " + ex.Message);
            return;
        }

        var root = Path.Combine(Path.GetTempPath(),
            "fufucode-projsw-" + Guid.NewGuid().ToString("N")[..8]);
        var projA = Path.Combine(root, "项目 甲");
        var projB = Path.Combine(root, "项目 乙");
        var appdata = Path.Combine(root, "appdata");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(Path.Combine(projB, ".pi"));
        File.WriteAllText(Path.Combine(projB, ".pi", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(projA, "a.txt"), "aaa");

        var window = new MainWindow(new AppOptions(
            AppSessionMode.Real, projA, null, node, cli, appdata));
        try
        {
            window.Show();
            // 等初始打开完成（遮罩隐藏）
            var deadline = DateTime.Now + TimeSpan.FromSeconds(90);
            while (window.FindControl<Border>("StartupOverlay")!.IsVisible &&
                   DateTime.Now < deadline)
            {
                await Task.Delay(300);
            }

            var vm = (MainViewModel)window.DataContext!;
            if (!RealSessionHost.PathEquals(vm.Sidebar.ProjectText, projA))
            {
                Fail($"初始项目异常：{vm.Sidebar.ProjectText}");
                return;
            }

            Pass($"初始打开项目 A（{vm.Sidebar.ProjectText}）");
            var sessionA = vm.Sidebar.Sessions.FirstOrDefault()?.Id;
            vm.Input.DraftText = "草稿-甲";

            // B 信任放弃 → A 保留可用
            window.AskTrustForTesting = _ => Task.FromResult<ProjectTrustDecision?>(null);
            await window.SwitchProjectForTestingAsync(projB);
            await DrainUiQueueAsync();
            vm = (MainViewModel)window.DataContext!;
            var declinedNote = vm.Timeline.Entries.OfType<ErrorEntryViewModel>()
                .LastOrDefault(e => e.Message?.Contains("未切换项目") == true);
            if (RealSessionHost.PathEquals(vm.Sidebar.ProjectText, projA) &&
                declinedNote is not null)
            {
                Pass("B 信任放弃：旧项目 A 保持可用并给出提示");
            }
            else
            {
                Fail($"信任放弃异常：project={vm.Sidebar.ProjectText} note={declinedNote?.Message}");
            }

            // B 信任 → 切换成功，会话/草稿隔离
            window.AskTrustForTesting = _ => Task.FromResult<ProjectTrustDecision?>(ProjectTrustDecision.Trust);
            await window.SwitchProjectForTestingAsync(projB);
            await DrainUiQueueAsync();
            vm = (MainViewModel)window.DataContext!;
            var sessionB = vm.Sidebar.Sessions.FirstOrDefault()?.Id;
            if (RealSessionHost.PathEquals(vm.Sidebar.ProjectText, projB) &&
                sessionB is not null && sessionB != sessionA &&
                vm.Input.DraftText == string.Empty)
            {
                Pass("切换到项目 B：会话不串线、A 草稿不泄漏");
            }
            else
            {
                Fail($"切 B 异常：project={vm.Sidebar.ProjectText} " +
                     $"sessA={sessionA} sessB={sessionB} draft=\"{vm.Input.DraftText}\"");
            }

            vm.Input.DraftText = "草稿-乙";
            // 切回 A：A 的草稿恢复
            await window.SwitchProjectForTestingAsync(projA);
            await DrainUiQueueAsync();
            vm = (MainViewModel)window.DataContext!;
            var sessionA2 = vm.Sidebar.Sessions.FirstOrDefault()?.Id;
            if (RealSessionHost.PathEquals(vm.Sidebar.ProjectText, projA) &&
                sessionA2 == sessionA && vm.Input.DraftText == "草稿-甲")
            {
                Pass("切回项目 A：会话恢复、草稿按会话隔离保留");
            }
            else
            {
                Fail($"切回 A 异常：project={vm.Sidebar.ProjectText} " +
                     $"sess={sessionA2} draft=\"{vm.Input.DraftText}\"");
            }

            // 最近项目顺序：A 最新、B 次之
            var recent = ProjectPreferences.LoadRecent(
                new DesktopMetadataStore(new AppDataLayout(appdata)));
            if (recent.Count >= 2 && RealSessionHost.PathEquals(recent[0], projA) &&
                RealSessionHost.PathEquals(recent[1], projB))
            {
                Pass("最近项目列表顺序正确（最近在前）");
            }
            else
            {
                Fail("最近项目异常：" + string.Join(" | ", recent));
            }
        }
        catch (Exception ex)
        {
            Fail("项目切换 realpi 异常：" + ex.GetBaseException().Message);
        }
        finally
        {
            try { window.Close(); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }


    /// <summary>
    /// H4 启停状态机（替身会话 + 注入上下文）：徽章状态、pending/active 差异、
    /// 撤销、应用成功/失败回滚、信任拒绝保留 pending、手动添加/移除。
    /// </summary>
    /// <summary>启用列表按项目持久化往返 + 项目隔离 + 缺失路径过滤。</summary>
    /// <summary>“添加扩展”入口校验：index.ts、package.json pi.extensions、.ts 文件通过；空目录/非扩展文件拒绝。</summary>
    /// <summary>
    /// 启动期扩展加载失败（替身注入 UserExtensionLoadException）：
    /// 遮罩显示“扩展 X 加载失败”并出现“停用该扩展并重试”；点击后从持久列表移除并重试。
    /// </summary>
    private static async Task TestStartupExtensionFailureAsync()
    {
        Console.WriteLine("[启动期扩展失败]");
        var badPath = @"C:\fake-ext\bad-ext";
        var window = new MainWindow(new AppOptions(AppSessionMode.Real, "C:/proj", null, null, null));
        var attempts = 0;
        string? disabledPath = null;
        window.OpenHostForTesting = _ =>
        {
            attempts++;
            return Task.FromException<RealSessionHost>(new UserExtensionLoadException(badPath));
        };
        window.DisableExtensionForTesting = path => disabledPath = path;
        window.Show();
        await Task.Delay(800);

        var overlay = window.FindControl<Border>("StartupOverlay")!;
        var text = window.FindControl<Avalonia.Controls.TextBlock>("StartupText")!;
        var disableButton = window.FindControl<Button>("StartupDisableExtensionButton")!;
        if (overlay.IsVisible && disableButton.IsVisible &&
            text.Text?.Contains("加载失败") == true && text.Text.Contains("bad-ext"))
        {
            Pass("启动失败遮罩：扩展加载失败文案 + “停用该扩展并重试”按钮");
        }
        else
        {
            Fail($"启动失败遮罩异常：overlay={overlay.IsVisible} disable={disableButton.IsVisible} " +
                 $"text=\"{text.Text}\"");
        }

        disableButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(500);
        if (disabledPath == badPath && attempts == 2)
        {
            Pass("停用并重试：路径已移除且重新尝试打开会话");
        }
        else
        {
            Fail($"停用重试异常：disabled={disabledPath} attempts={attempts}");
        }

        window.Close();
    }

