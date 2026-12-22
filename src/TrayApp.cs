using System.Diagnostics;

namespace WslSyncMonitor;

public sealed partial class TrayApp : ApplicationContext, IPopupActions
{
    Settings _settings;
    DateTime _settingsMtime;
    readonly StatusCollector _collector = new();
    readonly IconRenderer _icons = new();
    readonly NotifyIcon _tray;
    readonly DetailPopup _popup;
    readonly WidgetHost _widget;
    readonly ContextMenuStrip _menu;
    MenuOwnerForm _menuOwner;
    readonly System.Windows.Forms.Timer _refreshTimer = new();
    readonly System.Windows.Forms.Timer _hoverTimer = new() { Interval = 100 };
    readonly Updater _updater = new();
    readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 24 * 60 * 60 * 1000 };
    bool _handingOver; // fechando para outra instância (atualização ou instalação) assumir: não solta a distro
    bool _standby;     // atualização em andamento: a versão nova está abrindo e esta não age (ver EnterStandby)
    EventWaitHandle? _exitEvent;
    RegisteredWaitHandle? _exitWait;
    Version? _notifiedVersion;

    Snapshot? _snap;
    readonly CoalescingRunner _refresher;

    // hover (apenas no widget; o ícone da bandeja só responde a cliques)
    readonly HoverTracker _hover = new();
    bool _busy;
    string? _busyText;

    public TrayApp()
    {
        _refresher = new CoalescingRunner(RefreshCoreAsync);
        _settings = Settings.LoadOrDefault(out var settingsError);
        _settingsMtime = SettingsMtime();
        _activity.Ignored = _settings.Ignored();

        _popup = new DetailPopup(this); // cria o SynchronizationContext do WinForms
        _menu = BuildMenu();

        _menuOwner = new MenuOwnerForm(); // dona do menu: ver MenuOwnerForm
        // com um menu aberto, o widget (no modo por cima da barra) não se recoloca acima dele
        _menu.Opened += (_, _) => { if (_widget != null) _widget.MenuOpen = true; };
        _menu.Closed += (_, _) =>
        {
            _menuOwner.Hide(); // só existe para o menu: fechado, some (antes ficava aberta, invisível, no Alt+Tab)
            if (_widget == null) return;
            _widget.MenuOpen = false;
            _widget.BringAboveTaskbar();
        };
        _menu.Closing += KeepMenuOpenIfAsked;
        _popup.VisibleChanged += (_, _) =>
        {
            ScheduleHover(); // aberto: confere o mouse quando preciso; fechado: para
            if (!_popup.Visible) _widget?.BringAboveTaskbar();
            UpdateRefreshInterval(); // aberto: no ritmo normal (ShowPopup já pede uma leitura nova se a atual for velha)
        };

        _tray = new NotifyIcon
        {
            Icon = _icons.Render(TrayIconModel.From(null, false, false)),
            Text = AppName,
            Visible = true,
        };
        // menu e painel são tratados manualmente: esquerdo = painel, direito = menu (nunca os dois)
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) ShowMenu(Cursor.Position);
            else if (e.Button == MouseButtons.Left) { CloseMenu(); TogglePinned(Cursor.Position); }
        };
        if (settingsError != null) WarnInvalidSettings(settingsError, startup: true);
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && _snap?.St == StState.Running) OpenSyncthing(); };

        _widget = new WidgetHost(_settings);
        _widget.Clicked += () => { CloseMenu(); TogglePinned(_widget.PopupAnchor); };
        _widget.RightClicked += () => ShowMenu(Cursor.Position);
        // o mouse é conferido nos avisos de entrada e saída do widget e do painel, e nos instantes que o HoverTracker pede
        _widget.HoverStarted += () =>
        {
            _hover.WidgetEntered(DateTime.Now, enabled: _settings.HoverPopup && !_popup.Visible && !_menu.Visible);
            _hover.MouseEntered();
            HoverTick();
        };
        _widget.HoverEnded += () => { _hover.WidgetLeft(); _hover.LeaveSeen(); HoverTick(); };
        _popup.MouseEnter += (_, _) => { _hover.MouseEntered(); HoverTick(); };
        _popup.MouseLeave += (_, _) => { _hover.LeaveSeen(); HoverTick(); };
        _popup.Activated += (_, _) => ScheduleHover();  // com o foco, clicar fora fecha pela perda do foco
        _popup.Deactivate += (_, _) => ScheduleHover();
        _widget.OffsetChanged += SaveSettings;

        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); HoverTick(); }; // uma vez: o HoverTick agenda a próxima

        _refreshTimer.Tick += (_, _) => _ = _refresher.RunIfIdleAsync(); // já lendo: essa leitura serve
        InitGuard();
        StartSessionTrail();
        ApplySettings();
        _updateTimer.Tick += async (_, _) => await CheckUpdateAsync();
        _updateTimer.Start();
        _tray.BalloonTipClicked += (_, _) =>
        {
            // cada notificação leva para onde se resolve o que ela avisa
            if (_balloon == BalloonKind.Update && _updater.Available != null) InstallUpdate();
            else if (_balloon == BalloonKind.Health) ShowPopup(_widget.Visible ? _widget.PopupAnchor : Cursor.Position, pin: true);
        };
        StartRealTime();
        RequestRefresh();
        _ = CheckUpdateAsync(retryOnFail: true); // procura atualização logo ao iniciar (e depois a cada 24 h)
        ListenForExitRequests();
    }

    // ------------------------------------------------------------------ estado (atualização periódica)

    /// <summary>
    /// Lê o estado completo agora; se uma leitura já está em andamento, espera a próxima, feita logo depois dela
    /// (a em andamento pode ter começado antes da mudança que motivou o pedido). Ver <see cref="CoalescingRunner"/>.
    /// </summary>
    Task RefreshAsync() => _refresher.RunAsync();

    /// <summary>Lê o estado completo sem esperar o resultado (algo mudou).</summary>
    void RequestRefresh() => _ = RefreshAsync();

    async Task RefreshCoreAsync()
    {
        if (WslService.SessionEnding) return; // sessão terminando: nada de wsl.exe novos
        if (_standby) return;                 // a versão nova está assumindo
        try
        {
            ReloadSettingsIfChanged();
            // depois de soltar a distro, não executa nada dentro dela (deixa o WSL desligar por ociosidade)
            var snap = await _collector.RefreshAsync(_settings, RefreshRules.AllowDistroCommands(_guard, _stoppingDistro));
            if (_snap == null) _ = LoadWslVersionAsync(); // uma vez, para o painel
            if (_snap == null)
                Log.Info("atualização", $"primeira leitura do estado em {(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalSeconds:0.0} s " +
                    $"(WSL: {(snap.WslError ?? (snap.WslRunning ? "ligado" : "desligado"))}, Syncthing: {snap.StStatusText})");
            bool probe = RefreshRules.ShouldProbe(_snap, snap);
            _snap = snap;
            SetSyncthingUp(snap.St == StState.Running);
            if (probe) _ = ProbeSyncthingAsync();
            StartupHealthCheck(snap);
            StartKeptAliveAtLaunch(snap);
            GuardTick();
            UpdateRefreshInterval();
            ShowState();
            _ = RefreshDiskFreeAsync();
        }
        catch (WslService.SessionEndingException) { /* o Windows começou a encerrar a sessão no meio da atualização */ }
        catch (Exception ex)
        {
            Log.Failure("atualização", "refresh", "falha ao atualizar o estado: " + ex.Message);
            _tray.Text = Trim("Erro: " + ex.Message, 127);
        }
        if (!_readySignaled) { _readySignaled = true; SignalReadyAfterUpdate(); } // uma vez, mesmo se a leitura falhou
    }

    bool _readySignaled;

    /// <summary>
    /// Depois de uma atualização, com a primeira leitura feita (deu certo ou não: o app funciona): avisa a versão
    /// anterior, que então fecha, e apaga as sobras quando ela fechar.
    /// </summary>
    void SignalReadyAfterUpdate()
    {
        if (!Program.AfterUpdate) return;
        if (Program.PreviousPid is { } pid)
            try { if (!Updater.SignalReady(pid)) Log.Warn("atualização do app", "a versão anterior não esperava mais o aviso de pronta"); }
            catch (Exception ex) { Log.Warn("atualização do app", "avisar a versão anterior", ex); }
        Log.Info("atualização do app", $"versão {Updater.Current.ToString(3)} pronta");
        _ = Updater.CleanupAfterPreviousExitsAsync(Program.PreviousPid);
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>Ícone e texto da bandeja a partir do estado (regras em <see cref="TrayIconModel"/>).</summary>
    void UpdateTrayIcon() => UpdateTrayIcon(Display);

    void UpdateTrayIcon(Snapshot? shown)
    {
        var kept = shown?.Target is { } t && IsKeptAlive(t.Name);
        _tray.Icon = _icons.Render(TrayIconModel.From(shown, kept, _updater.Available != null, busy: _busyText != null));
        _tray.Text = _busyText != null
            ? Trim($"{AppName} · {_busyText}", 127)
            : TrayIconModel.Tooltip(shown, kept ? KeepAliveText : null, _updater.Available?.Version);
    }

    static DateTime SettingsMtime() { try { return File.GetLastWriteTimeUtc(Settings.FilePath); } catch { return default; } }

    void ReloadSettingsIfChanged()
    {
        var m = SettingsMtime();
        if (m == _settingsMtime) return;
        var fresh = Settings.TryLoad(out var error);
        if (fresh == null)
        {
            // inválido ou ainda sendo gravado: mantém as configurações atuais e tenta de novo na próxima atualização
            if (!_settingsErrorShown) WarnInvalidSettings(error, startup: false);
            _settingsErrorShown = true;
            return;
        }
        _settingsMtime = m;
        _settingsErrorShown = false;
        if (!string.Equals(fresh.Distro, _settings.Distro, StringComparison.OrdinalIgnoreCase)) ResetGuardForDistroChange();
        // só descarta a chave/URL descobertas se a configuração de acesso mudou
        bool accessChanged = fresh.ApiKey != _settings.ApiKey || fresh.SyncthingUrl != _settings.SyncthingUrl ||
                             fresh.SyncthingConfigPath != _settings.SyncthingConfigPath;
        // copia para a instância compartilhada com o widget
        bool ignoredChanged = !fresh.IgnoredFolders.ToHashSet().SetEquals(_settings.IgnoredFolders)
                              || !fresh.IgnoredDevices.ToHashSet().SetEquals(_settings.IgnoredDevices);
        bool keepAliveChanged = !string.Equals(fresh.KeepAliveDistro, _settings.KeepAliveDistro, StringComparison.OrdinalIgnoreCase);
        foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanWrite)) p.SetValue(_settings, p.GetValue(fresh));
        if (keepAliveChanged) ApplyKeepAliveFromSettings();
        _activity.Ignored = _settings.Ignored();
        if (ignoredChanged) RequestRefresh(); // tira (ou devolve) já das listas, sem esperar o próximo ciclo
        if (accessChanged) { _collector.InvalidateCredentials(); RestartEvents(); }
        ApplySettings();
    }

    bool _settingsErrorShown;

    enum BalloonKind { Other, Update, Health }
    BalloonKind _balloon;

    void ShowBalloon(BalloonKind kind, int ms, string title, string text, ToolTipIcon icon)
    {
        _balloon = kind;
        _tray.ShowBalloonTip(ms, title, text, icon);
    }

    // ------------------------------------------------------------------ verificação de pastas e dispositivos

    bool _healthChecked;

    /// <summary>
    /// Ao iniciar (como a busca de atualização): na primeira vez que o Syncthing estiver pronto nesta sessão,
    /// procura problemas em pastas e dispositivos e avisa só se houver algo e com o painel e os menus fechados.
    /// Com a distro desligada ao iniciar, acontece quando o Syncthing responder pela primeira vez.
    /// </summary>
    void StartupHealthCheck(Snapshot snap)
    {
        snap = Display ?? snap; // com o que os eventos já trouxeram (um dispositivo que conectou depois da leitura)
        if (_healthChecked || !HealthCheck.Ready(snap, _settings.StartupGraceSeconds,
                DateTime.Now - Process.GetCurrentProcess().StartTime)) return;
        _healthChecked = true;
        var issues = HealthCheck.Find(snap, DateTime.Now, _settings.DeviceStaleDays);
        Log.Info("verificação", issues.Count == 0 ? "pastas e dispositivos: tudo certo"
            : $"pastas e dispositivos: {string.Join("; ", issues.Select(i => i.Text))}");
        if (issues.Count > 0 && !UiOpen)
            ShowBalloon(BalloonKind.Health, 10000, "Pastas e dispositivos", HealthCheck.Summary(issues),
                issues.Any(i => i.Level == Level.Error) ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    /// <summary>Syncthing → Verificar pastas e dispositivos: o resultado numa janela.</summary>
    void ShowHealthCheck()
    {
        if (_snap == null) return;
        ShowText("Pastas e dispositivos", async () =>
        {
            // leitura nova antes de avaliar: com os eventos ao vivo, a última leitura completa pode ser de minutos atrás
            // (ex.: de quando a rede ainda não estava pronta e nenhum dispositivo tinha conectado)
            await RefreshAsync();
            if ((Display ?? _snap) is not { } snap) return "Ainda sem leitura do estado.";
            if (snap.St != StState.Running) return $"Não dá para verificar agora: {snap.StStatusText}.";
            var issues = HealthCheck.Find(snap, DateTime.Now, _settings.DeviceStaleDays);
            if (issues.Count == 0) return "Nenhum problema encontrado nas pastas e nos dispositivos mostrados no painel.";
            var text = string.Join("\n", issues.Select(i => (i.Level == Level.Error ? "✕ " : "! ") + i.Text)); // a janela converte \n
            // os arquivos com erro de cada pasta, para não ficar só na contagem
            foreach (var f in snap.Folders.Where(f => f.Errors > 0))
            {
                string detail;
                try { detail = FolderErrorsText(f, await _collector.GetFolderErrorsAsync(_settings, f.Id)); }
                catch (Exception ex) { detail = $"{f.Label}: não foi possível ler os arquivos com erro ({ex.Message})."; }
                text += "\n\n" + detail;
            }
            return text;
        });
    }

    void WarnInvalidSettings(string? error, bool startup) =>
        ShowBalloon(BalloonKind.Other, 8000, AppName,
            (startup ? "settings.json inválido; usando os padrões (cópia em settings.json.invalido). "
                     : "settings.json inválido; as configurações atuais foram mantidas. ") + error, ToolTipIcon.Warning);

    void SaveSettings()
    {
        _settings.Save();
        _settingsMtime = SettingsMtime();
        _activity.Ignored = _settings.Ignored(); // eventos de quem passou a ser ignorado deixam de contar já
    }

    void ApplySettings()
    {
        UpdateRefreshInterval();
        _refreshTimer.Start();
    }

    /// <summary>Lê menos vezes quando nada depende da leitura periódica (regras em <see cref="RefreshRules"/>).</summary>
    void UpdateRefreshInterval()
    {
        bool guardWatching = RefreshRules.GuardWatching(_guard, _idleTicks, _sessionWatch.AllWatched,
            timedKeepAlive: _keepAliveRequest is { Persist: false });
        int ms = (int)RefreshRules.Interval(_settings.RefreshSeconds, _eventsLive, _popup.Visible, guardWatching).TotalMilliseconds;
        if (_refreshTimer.Interval != ms) _refreshTimer.Interval = ms; // trocar reinicia a contagem: só quando muda
    }

    // ------------------------------------------------------------------ hover / clique

    /// <summary>Confere o mouse (nos avisos de entrada e saída e nos instantes pedidos; ver <see cref="HoverTracker"/>).</summary>
    void HoverTick()
    {
        var cur = Cursor.Position;
        var panelArea = _popup.Bounds; panelArea.Inflate(8, 8);
        var input = new HoverInput(
            Panel: _popup.State,
            OverWidget: _widget.Visible && _widget.ScreenBounds.Contains(cur),
            OverPanel: _popup.Visible && panelArea.Contains(cur),
            MenuOpen: _menu.Visible,
            ButtonDown: Control.MouseButtons != MouseButtons.None,
            OverMenu: (_itemMenu is { Visible: true } im && im.Bounds.Contains(cur)) || (_menu.Visible && _menu.Bounds.Contains(cur)));
        switch (_hover.Tick(DateTime.Now, input, _settings.HoverDelayMs))
        {
            case HoverAction.ShowPopup: ShowPopup(_widget.PopupAnchor, pin: false); break;
            case HoverAction.MouseLeft: _popup.Apply(PanelEvent.MouseLeft); break;
            case HoverAction.ClickOutside: _popup.Apply(PanelEvent.ClickOutside); break;
        }
        ScheduleHover();
    }

    /// <summary>
    /// Agenda a próxima conferência do mouse para o instante que importa (fim do atraso, fim da tolerância), ou nenhuma:
    /// os avisos de entrada e saída bastam. Antes, a cada 100 ms o tempo todo.
    /// </summary>
    void ScheduleHover()
    {
        _hoverTimer.Stop();
        if (_hover.NextCheck(DateTime.Now, _popup.State, panelFocused: Form.ActiveForm == _popup, _settings.HoverDelayMs) is not { } next) return;
        _hoverTimer.Interval = Math.Max(1, (int)Math.Ceiling(next.TotalMilliseconds));
        _hoverTimer.Start();
    }

    void ShowMenu(Point pt)
    {
        _popup.HidePopup();
        _hover.WidgetLeft();
        var dir = TaskbarInfo.Get().Edge switch
        {
            TaskbarEdge.Top => ToolStripDropDownDirection.BelowLeft,
            TaskbarEdge.Left => ToolStripDropDownDirection.AboveRight,
            _ => ToolStripDropDownDirection.AboveLeft,
        };
        if (_menuOwner.IsDisposed) _menuOwner = new MenuOwnerForm(); // por segurança: descartada por fora, cria outra
        _menuOwner.Show();
        Native.SetForegroundWindow(_menuOwner.Handle); // sem o foco, o menu não fecha ao clicar fora
        _menu.Show(_menuOwner, _menuOwner.PointToClient(pt), dir);
    }

    void CloseMenu() { if (_menu.Visible) _menu.Close(ToolStripDropDownCloseReason.AppClicked); }

    void TogglePinned(Point anchor)
    {
        // o clique que fechou o painel (perda de foco) não deve reabri‑lo
        if (!_popup.Visible && (DateTime.Now - _popup.LastHiddenAt).TotalMilliseconds < 300) return;
        if (_popup.Apply(PanelEvent.SourceClicked) == PanelAction.ShowClicked) ShowPopup(anchor, pin: true);
    }

    void ShowPopup(Point anchor, bool pin)
    {
        if (Display is { } shown) _popup.SetSnapshot(shown);
        _popup.ShowAt(anchor, pin);
        if (_snap == null || (DateTime.Now - _snap.Time).TotalSeconds > 2) RequestRefresh();
    }

    // ------------------------------------------------------------------ ações

    public void RefreshNow() => RequestRefresh();

    /// <summary>Botões do rodapé do painel (definidos em <see cref="PanelFooter"/>).</summary>
    public void RunFooterAction(FooterAction action)
    {
        switch (action)
        {
            case FooterAction.OpenSyncthing: OpenSyncthing(); break;
            case FooterAction.StartDistro when TargetDistro is { } d: _ = StartDistroAsync(d); break;
            case FooterAction.StopDistro when TargetDistro is { } d: _ = StopDistroAsync(d); break;
        }
    }

    void SetBusy(string? text)
    {
        _busyText = text;
        _popup.SetBusy(text);
        _renderUpdateMenuItem?.Invoke(); // "Atualizar para…" fica desativado durante a operação
        _widget.Busy = text != null;
        UpdateTrayIcon();
    }

    /// <summary>Outra instância (instalador, desinstalação) pede para esta fechar: sai com a saída segura.</summary>
    void ListenForExitRequests()
    {
        try
        {
            _exitEvent ??= AppInstance.CreateExitEvent();
            var ui = SynchronizationContext.Current!;
            _exitWait = ThreadPool.RegisterWaitForSingleObject(_exitEvent, (_, _) => ui.Post(_ => { if (!_exiting) RequestExit(); }, null), // já saindo: não vira "sair agora"
                null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) { Log.Warn("app", "escutar pedidos de saída", ex); }
    }

    void StopListeningForExitRequests()
    {
        _exitWait?.Unregister(null);
        _exitWait = null;
    }

    /// <summary>Preferências → Instalar…: instala esta cópia (ou abre a instalada, se for mais nova) e passa para ela.</summary>
    void InstallFromMenu()
    {
        var installer = Installer.ForCurrentUser();
        var installed = installer.InstalledVersion();
        var kind = InstallDecision.Decide(Updater.Current, installed);
        bool started;
        if (kind == InstallKind.InstalledIsNewer)
        {
            if (MessageBox.Show($"A versão {installed!.ToString(3)}, mais nova que esta, já está instalada. Abrir a versão instalada?",
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            started = Program.StartInstalled(installer);
        }
        else
        {
            using var form = new InstallForm(InstallDecision.Title(kind, Updater.Current, installed), installer.Paths.Directory,
                offerDontAsk: false);
            if (form.ShowDialog() != DialogResult.OK) return;
            started = Program.InstallAndStart(installer, form.Options);
        }
        if (!started) return;
        _handingOver = true;
        ExitThread();
    }

    static bool IsInstalled => InstallPaths.Current.IsInstalledExe(Environment.ProcessPath!);

    static void Uninstall() => Try(() =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Program.UninstallArg) { UseShellExecute = true }));

    // ------------------------------------------------------------------ atualização do app (GitHub)

    UpdateState _updateState = UpdateState.NotChecked;

    /// <summary>Painel ou algum menu aberto: o resultado de uma busca aparece neles, sem notificação.</summary>
    bool UiOpen => _popup.Visible || _menu.Visible || _itemMenu is { Visible: true };

    void SetUpdateState(UpdateState state)
    {
        _updateState = state;
        _popup.SetUpdate(state);
        _renderUpdateMenuItem?.Invoke(); // menu aberto: o item mostra o andamento e o resultado na hora
        UpdateTrayIcon(); // marca de atualização pendente
    }

    /// <summary>Painel (recarregar, clique na versão) e menu: o resultado aparece no painel e no menu, sem notificação.</summary>
    public void CheckForUpdate() => _ = CheckUpdateAsync();

    async Task CheckUpdateAsync(bool retryOnFail = false)
    {
        if (_updateState.Status == UpdateStatus.Checking) return;
        var previous = _updateState;
        SetUpdateState(UpdateState.Checking);
        try
        {
            var u = await _updater.CheckAsync();
            SetUpdateState(u != null ? UpdateState.Found(u.Version, DateTime.Now) : UpdateState.UpToDate(DateTime.Now));
            Log.Recovered("atualização do app", "update", "verificação de atualizações voltou a funcionar");
            if (u != null && u.Version != _notifiedVersion) Log.Info("atualização do app", $"versão {u.Version.ToString(3)} disponível");
            if (UpdateNotice.ShouldNotify(u?.Version, _notifiedVersion, UiOpen))
                ShowBalloon(BalloonKind.Update, 10000, AppName,
                    $"Versão {u!.Version.ToString(3)} disponível. Clique aqui, no painel ou no menu para atualizar.", ToolTipIcon.Info);
            if (u != null) _notifiedVersion = u.Version; // vista no painel ou no menu também conta: não repete
        }
        catch (Exception ex)
        {
            Log.Failure("atualização do app", "update", "verificar atualizações: " + ex.Message);
            // falhou mas já se sabia de uma versão nova: continua oferecendo
            SetUpdateState(previous.Status == UpdateStatus.Available ? previous : UpdateState.Failed(ex.Message));
            if (retryOnFail)
            {
                // ao iniciar com o Windows a rede costuma ainda não estar pronta: tenta mais uma vez depois
                await Task.Delay(TimeSpan.FromMinutes(5));
                if (!_exiting) await CheckUpdateAsync();
            }
        }
    }

    public async void InstallUpdate()
    {
        if (_updater.Available is not { } u || _busy) return;
        _busy = true;
        SetBusy($"Baixando a versão {u.Version.ToString(3)}…");
        Process? next = null;
        using var download = _updateDownload = new CancellationTokenSource();
        try
        {
            Log.Info("atualização do app", $"instalando a versão {u.Version.ToString(3)}");
            using var ready = Updater.CreateReadySignal(Environment.ProcessId);
            next = await _updater.InstallAsync(u, download.Token); // se nem iniciar, o executável já voltou
            // de prontidão: a nova assume (mutex, distros seguradas) e esta só fecha quando ela avisar que está pronta
            EnterStandby();
            if (await Updater.WaitReady(ready, next, Updater.StartTimeout))
            {
                // a nova versão assumiu a distro (AdoptKeepAlives): não solta nada ao sair
                _handingOver = true;
                ExitThread();
                return;
            }
            Log.Warn("atualização do app", $"a versão {u.Version.ToString(3)} não ficou pronta; voltando para a atual");
            bool back = ResumeAfterFailedUpdate(next);
            if (_handingOver) return; // outra instância assumiu: esta já está fechando (sem voltar duas vezes)
            throw new InvalidOperationException("a versão nova não iniciou" +
                (back ? "; a atual continua." : " e não foi possível voltar o executável anterior."));
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            Log.Info("atualização do app", "download cancelado: o app está saindo");
        }
        catch (Exception ex)
        {
            if (_standby) ResumeAfterFailedUpdate(next); // falha inesperada no meio da troca
            if (_handingOver) return;                    // outra instância assumiu
            _busy = false;
            SetBusy(null);
            Log.Error("atualização do app", $"instalar a versão {u.Version.ToString(3)}", ex);
            if (MessageBox.Show($"Não foi possível atualizar: {ex.Message}\n\nAbrir a página da versão para baixar manualmente?",
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                try { Process.Start(new ProcessStartInfo(u.PageUrl) { UseShellExecute = true }); } catch { }
        }
        finally
        {
            _updateDownload = null;
            next?.Dispose();
        }
    }

    /// <summary>Download da atualização em andamento (sair o cancela).</summary>
    CancellationTokenSource? _updateDownload;

    /// <summary>
    /// A versão nova não ficou pronta: encerra o que sobrou dela, volta o executável anterior e retoma o mutex e a
    /// proteção. Se outra instância segura o mutex mesmo assim, é ela quem protege: esta fecha sem soltar nada.
    /// true: o executável anterior voltou.
    /// </summary>
    bool ResumeAfterFailedUpdate(Process? next)
    {
        try { if (next is { HasExited: false }) { next.Kill(); next.WaitForExit(5000); } } catch { /* já saiu */ }
        bool back = false;
        try { back = Updater.Rollback(Environment.ProcessPath!); }
        catch (Exception ex) { Log.Error("atualização do app", "voltar o executável anterior", ex); }
        // a nova já fechou: o mutex está livre (ou abandonado por ela), então a espera é curta
        if (AppInstance.Current?.Reacquire(TimeSpan.FromSeconds(5)) == false)
        {
            Log.Warn("atualização do app", "outra instância segura o mutex; esta fecha sem soltar nada");
            _handingOver = true;
            ExitThread();
            return back;
        }
        LeaveStandby();
        return back;
    }

    /// <summary>
    /// De prontidão durante a atualização: a nova versão está abrindo. Esta some da tela e para de agir (leituras,
    /// proteção, distros seguradas), sem soltar nada, e libera o mutex para a nova assumir. A proteção ao desligar o
    /// Windows continua até esta fechar (a nova ainda pode não ter começado).
    /// </summary>
    void EnterStandby()
    {
        _standby = true;
        CancelVerify();
        // ao voltar (se a nova falhar), a proteção recomeça do zero: confere sessões e sincronização antes de soltar
        _guard = GuardState.Off;
        _idleTicks = 0;
        StopListeningForExitRequests(); // um pedido de saída (instalador) agora é para a nova versão
        CloseMenu();
        _popup.HidePopup();
        _refreshTimer.Stop();
        _tray.Visible = false;
        _widget.Suspended = true;
        AppInstance.Current?.Release();
        Log.Info("atualização do app", "de prontidão: a versão nova está abrindo");
    }

    /// <summary>A versão nova não ficou pronta: esta volta a agir como antes.</summary>
    void LeaveStandby()
    {
        _standby = false;
        _tray.Visible = true;
        _widget.Suspended = false;
        // a nova pode ter segurado uma distro antes de falhar: esta assume, como assumiria numa atualização
        try { WslService.AdoptKeepAlives(); } catch (Exception ex) { Log.Warn("proteção", "assumir as distros da versão que falhou", ex); }
        _refreshTimer.Start();
        ListenForExitRequests();
        WriteAlive(); // o rastro volta a ser desta instância
        RequestRefresh();
        Log.Info("atualização do app", "a versão atual voltou a agir");
    }

    protected override void ExitThreadCore()
    {
        Log.Info("app", _handingOver ? "fechado para a nova versão assumir" : "fechado");
        StopRealTime();
        if (!_handingOver) WslService.Release();
        _exitWait?.Unregister(null);
        _exitEvent?.Dispose();
        _updateTimer.Stop();
        _aliveTimer.Stop();
        EraseSessionTrail();
        _updater.Dispose();
        _shutdownWatcher?.Dispose();
        _tray.Visible = false;
        _refreshTimer.Stop();
        _hoverTimer.Stop();
        _sessionWatch.Dispose();
        _tray.Dispose();
        _popup.Dispose();
        _menuOwner.Dispose();
        _widget.Dispose();
        _icons.Dispose();
        _collector.Dispose();
        base.ExitThreadCore();
    }
}
