using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Management.Automation;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Toolkit.App
{
    /// <summary>
    /// Interfaz para el técnico en sitio. Misma lógica que el modo desatendido:
    /// por debajo llama al mismo Invoke-ToolkitRun.ps1 embebido, de modo que
    /// GUI y despliegue masivo no pueden divergir.
    ///
    /// Cada módulo tiene su propia página (Ubicación, Aplicaciones, Red, Soporte,
    /// Usuarios) con sus opciones y sus botones: el técnico ejecuta una cosa
    /// cada vez y ve en la salida de abajo solo lo que pidió.
    ///
    /// La página "Usuarios" es la excepción deliberada: cambiar contraseñas o
    /// borrar cuentas es interactivo por naturaleza y no se despliega en masa.
    /// Llama directamente a las funciones de Toolkit.Users.psm1.
    /// </summary>
    public sealed class MainForm : Form
    {
        private readonly CommandLineArgs _args;

        private RichTextBox _log;
        private Label _status, _elapsed;
        private PictureBox _statusIcon;
        private Button _btnCancel;
        private ProgressBar _progress;
        private SplitContainer _split;
        private Timer _clock;
        private DateTime _busySince;
        private bool _busy;

        // Navegación: menú a la izquierda, por grupos, y una página visible cada vez.
        private FlowLayoutPanel _nav;
        private Panel _content;
        private readonly List<Button> _navButtons = new List<Button>();
        private readonly List<Panel> _pages = new List<Panel>();
        private readonly List<string[]> _pageHeads = new List<string[]>();   // título y descripción
        private Label _pageTitle, _pageDesc;
        private int _pageApps = -1, _pageUsers = -1, _pageFirewall = -1;

        // Botones que lanzan una ejecución; se bloquean todos mientras hay una en curso.
        private readonly List<Button> _actionButtons = new List<Button>();

        // Página Ubicación
        private CheckBox _chkLockDown, _chkBrowsers, _chkGetPosition;

        // Página Aplicaciones
        private ListView _apps;
        private Label _appsHint;
        private bool _appsLoaded;

        // Página Red
        private NumericUpDown _pingCount;

        // Página Firewall y bloqueos
        private TextBox _fwTarget, _wfExtra;
        private ListView _fwRules;
        private Button _btnFwUnblock, _btnFwUnblockAll;
        private FlowLayoutPanel _wfCats;
        private CheckBox _wfHosts;
        private bool _fwLoaded;

        // Página Usuarios
        private ListView _users;
        private Button _btnUsersRefresh, _btnUserNew, _btnUserPwd, _btnUserNoPwd, _btnUserToggle, _btnUserDelete;
        private bool _usersLoaded;

        // Runspace único para toda la ventana. Se abre en segundo plano nada más
        // mostrarse el formulario (ver Load) para que el primer clic no pague el
        // arranque (runspace + 6 módulos + Initialize-Toolkit: 1.5-2.5 s).
        private Task<ScriptHost> _hostTask;
        private readonly object _hostLock = new object();

        // Log de la GUI por lotes: los scripts emiten cientos de líneas seguidas y
        // repintar el RichTextBox una a una (BeginInvoke + AppendText + ScrollToCaret)
        // congela la ventana. Se encolan y se vuelcan de una vez en el hilo de la UI.
        private readonly Queue<KeyValuePair<LogLevel, string>> _pendingLog = new Queue<KeyValuePair<LogLevel, string>>();
        private int _flushScheduled;

        private const string PrepMessage = "Preparando módulos...";

        private sealed class UserRow
        {
            public string Name, FullName, Sid, ProfilePath, LastLogon;
            public bool Enabled, LockedOut, IsAdmin, PasswordRequired, BuiltIn, SessionOpen, IsCurrentUser, HasProfile;
        }

        public MainForm(CommandLineArgs args)
        {
            _args = args;
            BuildUi();
            WindowPlacement.Restore(this, _split);
            FormClosing += (s, e) => WindowPlacement.Save(this, _split);
            FormClosed += (s, e) =>
            {
                Task<ScriptHost> t;
                lock (_hostLock) t = _hostTask;
                if (t != null && t.Status == TaskStatus.RanToCompletion)
                {
                    try { t.Result.Dispose(); } catch { }
                }
            };
        }

        private void BuildUi()
        {
            // Escalado DPI: el manifiesto declara la app PerMonitorV2, así que Windows
            // NO la estira. Todas las medidas de este archivo son a 96 ppp y WinForms
            // las multiplica al 125 %/150 %... PERO solo si el layout está suspendido
            // cuando se asigna AutoScaleDimensions: si no, escala en ese instante (con
            // el formulario vacío) y los controles que se añaden después se quedan a
            // 96 ppp con el texto grande. Es el mismo patrón que genera el diseñador:
            // SuspendLayout -> construir -> ResumeLayout + PerformLayout.
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);

            Text = Program.AppName;
            if (EmbeddedScripts.AppIcon != null) Icon = EmbeddedScripts.AppIcon;
            Font = Theme.Body;
            BackColor = Theme.Window;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(940, 600);

            // Orden de dock (se procesa del último al primero): barra de estado abajo,
            // progreso justo encima, menú a la izquierda y el resto para el cuerpo.
            var side = BuildSidebar(); var split = BuildSplit(); var status = BuildStatusBar();
            Controls.AddRange(new Control[] { split, side, _progress, status });

            ResumeLayout(false);
            PerformLayout();   // aquí se escala todo a la vez

            // Tamaño inicial (ya en píxeles de dispositivo): el preferido, pero nunca
            // más grande que la pantalla (portátiles de 1366x768 con la barra de
            // tareas, monitores pequeños...).
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(Theme.Px(1120), area.Width - 40),
                            Math.Min(Theme.Px(800),  area.Height - 40));

            // La distancia del separador se fija cuando el formulario ya tiene su
            // tamaño real (escalado DPI incluido); antes, WinForms la recorta.
            Load += (s, e) =>
            {
                if (!WindowPlacement.HasSavedSplitter)
                {
                    var want = (int)(_split.Height * 0.66);
                    want = Math.Max(_split.Panel1MinSize, Math.Min(want, _split.Height - _split.Panel2MinSize - _split.SplitterWidth));
                    try { _split.SplitterDistance = want; } catch (ArgumentException) { }
                }
                SelectPage(0);
                WarmUpHost();
            };

        }

        // -------------------------------------------------------------------
        //  Menú lateral: páginas por grupos; abajo, equipo, usuario y "Acerca de"
        // -------------------------------------------------------------------
        private Control BuildSidebar()
        {
            var side = new Panel { Dock = DockStyle.Left, Width = 204, BackColor = Theme.Window };
            _nav = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, Padding = new Padding(0, 6, 0, 0)
            };

            var about = Theme.MakeButton("Acerca de");
            about.Dock = DockStyle.Bottom;
            about.AutoSize = false;
            about.Height = 30;
            about.FlatAppearance.BorderSize = 0;
            about.BackColor = Theme.Window;
            about.Padding = new Padding(14, 0, 0, 0);
            about.TextAlign = ContentAlignment.MiddleLeft;
            about.Click += (s, e) => ShowAbout();
            var machine = new Label
            {
                Dock = DockStyle.Bottom, Height = 62, AutoEllipsis = true, Padding = new Padding(17, 6, 6, 0),
                Text = "Equipo: " + Environment.MachineName + "\nUsuario: " + Environment.UserName + "\nVersión " + Program.AppVersion(),
                Font = Theme.Small, ForeColor = Theme.TextMuted
            };
            side.Controls.Add(_nav);
            side.Controls.Add(machine);
            side.Controls.Add(about);
            side.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 1, BackColor = Theme.Border });
            return side;
        }

        // -------------------------------------------------------------------
        //  Cuerpo: páginas arriba, salida abajo, separador arrastrable
        // -------------------------------------------------------------------
        private Control BuildSplit()
        {
            // --- Panel superior: título de la página y la página activa ---
            _content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };

            // Orden y grupos por lo que el técnico viene a hacer. Se abre en Soporte.
            AddGroup("RESOLVER PROBLEMAS");
            AddPage("Soporte", "Busca el problema. Revisar solo mira; los demás botones hacen cambios y casi todos piden confirmación.", BuildSupportPage());
            AddPage("Red", "Mide latencia, pérdida, DNS, puertos y certificados hacia los servicios de la empresa. No cambia nada.", BuildNetworkPage());
            _pageFirewall = AddPage("Firewall y sitios web", "Averigua si el firewall corta una conexión, y bloquea programas o sitios.", BuildFirewallPage());
            AddPage("Carpetas compartidas", "Para cuando alguien sigue entrando a una carpeta sin que se le pida la contraseña.", BuildSharesPage());
            AddGroup("CONFIGURAR EL EQUIPO");
            AddPage("Alta de puesto", "Deja un equipo nuevo listo en un solo paso. Desmarca lo que no aplique.", BuildSetupPage());
            AddPage("Ubicación", "Activa la ubicación de Windows y de los navegadores para el check-in de Zoho. No hace falta reiniciar.", BuildLocationPage());
            _pageApps  = AddPage("Aplicaciones", "Instala, actualiza o quita las aplicaciones del catálogo.", BuildAppsPage());
            _pageUsers = AddPage("Usuarios", "Cuentas locales de este equipo.", BuildUsersPage());

            _pageTitle = new Label
            {
                Dock = DockStyle.Top, Height = 38, Font = Theme.Heading, ForeColor = Theme.Text,
                Padding = new Padding(13, 10, 0, 0), AutoEllipsis = true
            };
            _pageDesc = new Label
            {
                Dock = DockStyle.Top, Height = 30, Font = Theme.Body, ForeColor = Theme.TextMuted,
                Padding = new Padding(15, 4, 12, 0), AutoEllipsis = true
            };
            var card = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
            card.Controls.Add(_content);
            card.Controls.Add(Theme.Rule(DockStyle.Top));
            card.Controls.Add(_pageDesc);
            card.Controls.Add(_pageTitle);

            // --- Panel inferior: cabecera "Salida" con sus botones y el log ---
            _log = new RichTextBox
            {
                Dock = DockStyle.Fill, ReadOnly = true,
                BackColor = Theme.Surface, ForeColor = Theme.Text,
                Font = Theme.Mono, BorderStyle = BorderStyle.None,
                WordWrap = false, ScrollBars = RichTextBoxScrollBars.Both,
                DetectUrls = false
            };
            var logPad = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(14, 2, 4, 6) };
            logPad.Controls.Add(_log);

            var logHead = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = Theme.Surface };
            var logTitle = new Label
            {
                Text = "Resultado", Dock = DockStyle.Left, Width = 120, Font = Theme.Section, ForeColor = Theme.Text,
                TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0)
            };
            var logTools = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 4, 6, 0), WrapContents = false
            };
            var bLogs  = SmallTool("Abrir carpeta de logs");
            var bHist  = SmallTool("Historial");
            bHist.Click += (s, e) => ShowHistory();
            var bClear = SmallTool("Limpiar");
            var bCopy  = SmallTool("Copiar");
            bCopy.Click += (s, e) =>
            {
                try { Clipboard.SetText(_log.Text); SetStatus(StatusKind.Info, "Salida copiada al portapapeles."); }
                catch (Exception ex) { SetStatus(StatusKind.Error, "No se pudo copiar: " + ex.Message); }
            };
            bClear.Click += (s, e) => _log.Clear();
            bLogs.Click += (s, e) =>
            {
                var dir = System.IO.Path.Combine(_args.Root, "logs");
                try { System.Diagnostics.Process.Start("explorer.exe", System.IO.Directory.Exists(dir) ? dir : _args.Root); } catch { }
            };
            logTools.Controls.AddRange(new Control[] { bLogs, bHist, bClear, bCopy });
            logHead.Controls.AddRange(new Control[] { logTitle, logTools });

            var logCard = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
            logCard.Controls.Add(logPad);
            logCard.Controls.Add(logHead);
            logCard.Controls.Add(Theme.Rule(DockStyle.Top));

            // Panel1 es el fijo: al agrandar la ventana, el espacio extra va al log.
            _split = new SplitContainer
            {
                // Tamaño inicial antes que los mínimos: con el de fábrica (150x100) no caben y lanza una excepción.
                Orientation = Orientation.Horizontal, Size = new Size(1000, 1000), SplitterDistance = 500,
                Dock = DockStyle.Fill, 
                FixedPanel = FixedPanel.Panel1, SplitterWidth = 8,
                Panel1MinSize = Theme.Px(160), Panel2MinSize = Theme.Px(170), BackColor = Theme.Window
            };
            _split.Panel1.Controls.Add(card);
            _split.Panel2.Controls.Add(logCard);
            // Al encoger la ventana, WinForms conserva Panel1 aunque aplaste el resultado
            // por debajo de su mínimo: aquí se recorta Panel1 para que siga leyéndose.
            _split.SizeChanged += (s, e) =>
            {
                var max = _split.Height - _split.Panel2MinSize - _split.SplitterWidth;
                if (max >= _split.Panel1MinSize && _split.SplitterDistance > max) _split.SplitterDistance = max;
            };
            // Pista visual de que el separador se puede arrastrar.
            _split.Paint += (s, e) =>
            {
                var r = _split.SplitterRectangle;
                using (var pen = new Pen(Theme.Border, 2))
                {
                    int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
                    e.Graphics.DrawLine(pen, cx - Theme.Px(18), cy, cx + Theme.Px(18), cy);
                }
            };
            return _split;
        }

        /// <summary>Botón discreto de la cabecera del log (sin borde, se ilumina al pasar).</summary>
        private static Button SmallTool(string text)
        {
            var b = Theme.MakeButton(text);
            b.FlatAppearance.BorderSize = 0;
            b.Font = Theme.Small;
            b.MinimumSize = new Size(0, 28);
            b.Margin = new Padding(4, 0, 0, 0);
            return b;
        }

        private void AddGroup(string title) =>
            _nav.Controls.Add(new Label
            {
                Text = title, AutoSize = false, Size = new Size(200, 30), Font = Theme.Group, ForeColor = Theme.TextMuted,
                TextAlign = ContentAlignment.BottomLeft, Padding = new Padding(14, 0, 0, 5), Margin = new Padding(0, 6, 0, 0)
            });

        private int AddPage(string title, string description, Panel page)
        {
            int index = _pages.Count;
            var b = Theme.MakeButton(title, Theme.ButtonKind.Secondary, 203);
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.Padding = new Padding(14, 0, 0, 0);
            b.Margin = new Padding(0);
            b.BackColor = Theme.Window;
            b.FlatAppearance.BorderSize = 0;
            b.Tag = false;
            b.Click += (s, e) => SelectPage(index);
            // Barra de acento a la izquierda de la página activa.
            b.Paint += (s, e) =>
            {
                if (!(bool)b.Tag) return;
                using (var br = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(br, 0, 0, Theme.Px(4), b.Height);
            };
            _navButtons.Add(b);
            _nav.Controls.Add(b);

            page.Dock = DockStyle.Fill;
            page.Visible = false;
            _pages.Add(page);
            _pageHeads.Add(new[] { title, description });
            _content.Controls.Add(page);
            return index;
        }

        private async void SelectPage(int index)
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                bool on = i == index;
                _pages[i].Visible = on;
                var b = _navButtons[i];
                b.Tag = on;
                b.BackColor = on ? Theme.Surface : Theme.Window;
                b.Font = on ? Theme.BodyBold : Theme.Body;
                b.Invalidate();
            }
            _pageTitle.Text = _pageHeads[index][0];
            _pageDesc.Text  = _pageHeads[index][1];

            // Las listas se cargan la primera vez que se abre la página: no tiene
            // sentido pagarlo al arrancar. Con algo en curso no se lanza otra
            // ejecución sobre el mismo runspace; se cargará al volver a la página.
            if (_busy) return;
            if (index == _pageUsers && !_usersLoaded) await RefreshUsers();
            if (index == _pageFirewall && !_fwLoaded) await RefreshFirewallPage();
            if (index == _pageApps  && !_appsLoaded)  await RefreshApps();
        }

        // -------------------------------------------------------------------
        //  Barra de estado: icono, texto, tiempo transcurrido y Cancelar
        // -------------------------------------------------------------------
        private Control BuildStatusBar()
        {
            var bar = new Panel { Dock = DockStyle.Bottom, Height = 42, BackColor = Theme.Window };
            _statusIcon = new PictureBox
            {
                Dock = DockStyle.Left, Width = 34, SizeMode = PictureBoxSizeMode.CenterImage,
                Padding = new Padding(16, 0, 0, 0)
            };
            _status = new Label
            {
                Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Theme.Text, Font = Theme.Body, Padding = new Padding(4, 0, 0, 0)
            };
            _elapsed = new Label
            {
                Dock = DockStyle.Right, Width = 60, TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Theme.TextMuted, Font = Theme.Mono, Visible = false
            };
            _btnCancel = Theme.MakeButton("Cancelar", Theme.ButtonKind.Danger);
            _btnCancel.Dock = DockStyle.Right;
            _btnCancel.AutoSize = false;
            _btnCancel.Width = 112;
            _btnCancel.Margin = new Padding(0);
            _btnCancel.Visible = false;
            _btnCancel.Click += (s, e) => CancelCurrent();
            var cancelHost = new Panel { Dock = DockStyle.Right, Width = 112 + 16, Padding = new Padding(8, 4, 16, 4) };
            cancelHost.Controls.Add(_btnCancel);

            bar.Controls.AddRange(new Control[] { _status, _statusIcon, _elapsed, cancelHost, Theme.Rule(DockStyle.Top) });

            _progress = new ProgressBar { Dock = DockStyle.Bottom, Height = 3, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25, Visible = false };

            _clock = new Timer { Interval = 1000 };
            _clock.Tick += (s, e) => _elapsed.Text = (DateTime.Now - _busySince).ToString(@"m\:ss");

            SetStatus(StatusKind.Info, "Listo.");
            return bar;
        }

        private enum StatusKind { Info, Ok, Busy, Warn, Error }

        private void SetStatus(StatusKind kind, string text)
        {
            string glyph; Color color;
            switch (kind)
            {
                case StatusKind.Ok:    glyph = Theme.GlyphOk;      color = Theme.Ok;     break;
                case StatusKind.Busy:  glyph = Theme.GlyphClock;   color = Theme.Accent; break;
                case StatusKind.Warn:  glyph = Theme.GlyphWarning; color = Theme.Warn;   break;
                case StatusKind.Error: glyph = Theme.GlyphError;   color = Theme.Danger; break;
                default:               glyph = Theme.GlyphInfo;    color = Theme.Accent; break;
            }
            _statusIcon.Image = Theme.Glyph(glyph, color, 18);
            _status.Text = text;
        }

        /// <summary>
        /// Arranca el runspace compartido en segundo plano mientras el técnico mira
        /// la ventana. Los botones siguen activos: si pulsa uno antes de que termine,
        /// SharedHost() simplemente espera a que acabe (en el hilo de trabajo).
        /// </summary>
        private async void WarmUpHost()
        {
            SetStatus(StatusKind.Busy, PrepMessage);
            _progress.Visible = true;
            string error = null;
            try { await StartHost(); }
            catch (Exception ex) { error = ex.Message; }
            // Si mientras tanto ya hay una acción en marcha, no pisar su estado.
            if (!_busy)
            {
                _progress.Visible = false;
                if (error == null)
                {
                    // Fuera la cabecera técnica del arranque (queda en el archivo de log).
                    FlushLog();
                    _log.Clear();
                    Append(LogLevel.Debug, "Aquí aparece el resultado de cada acción.");
                    SetStatus(StatusKind.Info, "Listo.");
                }
                else SetStatus(StatusKind.Error, "No se pudieron cargar los módulos: " + error);
            }
        }

        private Task<ScriptHost> StartHost()
        {
            lock (_hostLock)
            {
                if (_hostTask == null || _hostTask.IsFaulted)
                {
                    _hostTask = Task.Run(() =>
                    {
                        var h = new ScriptHost();
                        h.Output += (s, e) => Append(e.Level, e.Text);
                        h.Open();
                        h.Invoke("param($Root) Initialize-Toolkit -Root $Root",
                            new Dictionary<string, object> { { "Root", _args.Root } });
                        return h;
                    });
                }
                return _hostTask;
            }
        }

        /// <summary>
        /// Runspace compartido por TODA la ventana: orquestador (Ubicación, Apps,
        /// Red), Soporte y Usuarios. Se abre una vez (en segundo plano, al cargar
        /// el formulario) y se reutiliza. Bloquea hasta que esté listo: llamar
        /// siempre desde un hilo de trabajo (Task.Run), nunca desde el de la UI.
        /// </summary>
        private ScriptHost SharedHost()
        {
            return StartHost().GetAwaiter().GetResult();
        }

        private void CancelCurrent()
        {
            Task<ScriptHost> t;
            lock (_hostLock) t = _hostTask;
            if (t == null || t.Status != TaskStatus.RanToCompletion) return;
            if (!Dialogs.Confirm(this, "Cancelar la operación",
                "Se detendrá la operación en curso.\n\nSi estaba aplicando cambios, pueden quedar a medias: " +
                "usa 'Revisar' para ver el estado y 'Revertir' si hace falta.",
                "Detener ahora", danger: true, cancelText: "Seguir esperando")) return;
            _btnCancel.Enabled = false;
            SetStatus(StatusKind.Warn, "Cancelando...");
            t.Result.Cancel();
        }

        // -------------------------------------------------------------------
        //  Página Ubicación
        // -------------------------------------------------------------------
        private Panel BuildLocationPage()
        {
            var page = NewPage();
            var stack = NewStack();

            _chkLockDown    = Theme.Check("Impedir que el usuario desactive la ubicación desde Configuración (recomendado)", true);
            _chkBrowsers    = Theme.Check("Permitir la ubicación en Chrome, Edge y Firefox sin preguntar (check-in de Zoho)", true);
            _chkGetPosition = Theme.Check("Obtener coordenadas reales al verificar (tarda hasta 20 s; útil en el piloto)", false);
            stack.Controls.Add(_chkLockDown);
            stack.Controls.Add(_chkBrowsers);
            stack.Controls.Add(_chkGetPosition);

            var activate = NewButton("Activar ubicación", Theme.ButtonKind.Primary);
            var audit    = NewButton("Revisar", Theme.ButtonKind.Secondary);
            var checkIn  = NewButton("Comprobar check-in Zoho", Theme.ButtonKind.Secondary);
            var geoTest  = NewButton("Probar en el navegador", Theme.ButtonKind.Secondary);
            var settings = NewButton("Ajustes", Theme.ButtonKind.Secondary);
            var rollback = NewButton("Revertir", Theme.ButtonKind.Danger);

            var tip = new ToolTip();
            tip.SetToolTip(activate,
                "Un solo clic: arranca el servicio de ubicación, activa el interruptor, el consentimiento de todos los\n" +
                "usuarios, las políticas y el permiso de los navegadores; después comprueba que el check-in funciona.");
            tip.SetToolTip(audit,    "Muestra el estado actual sin modificar nada.");
            tip.SetToolTip(checkIn,  "Recorre todo lo que necesita el check-in de Zoho y dice qué falta. No modifica nada.");
            tip.SetToolTip(rollback, "Deshace los cambios de registro que hizo el toolkit en este equipo.");
            tip.SetToolTip(geoTest,  "Abre una página local que pide la ubicación igual que Zoho y muestra coordenadas, precisión o el error exacto.");
            tip.SetToolTip(settings, "Abre Configuración > Privacidad > Ubicación de Windows (ahí se fija la ubicación predeterminada).");

            activate.Click += (s, e) => ActivateLocation();
            audit.Click    += async (s, e) => await Execute("location", reportOnly: true);
            checkIn.Click  += async (s, e) => await Execute("location", reportOnly: true, checkIn: true);
            geoTest.Click  += async (s, e) => await RunSupport("Prueba en el navegador",
                "param($Root) Open-BrowserGeoTest -Root $Root | Out-Null",
                parameters: new Dictionary<string, object> { { "Root", _args.Root } });
            settings.Click += async (s, e) => await RunSupport("Ajustes de ubicación", "Open-LocationSettings");
            rollback.Click += (s, e) => Rollback();

            stack.Controls.Add(NewButtonRow(activate, checkIn, audit, geoTest, settings, rollback));

            page.Controls.Add(stack);
            return page;
        }

        // -------------------------------------------------------------------
        //  Página Aplicaciones
        // -------------------------------------------------------------------
        private Panel BuildAppsPage()
        {
            var page = NewPage();
            page.AutoScroll = false;

            _appsHint = Theme.Hint("Aplicaciones del catálogo. Marca las que quieras instalar; Comprobar instaladas revisa todas si no marcas ninguna.");

            // Lista con casillas y estado por fila: instalada / falta / desactualizada /
            // sin instalador. El estado se calcula al cargar (solo lee el registro).
            _apps = new ListView
            {
                Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
                MultiSelect = false, HideSelection = false, GridLines = false,
                BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body, Margin = new Padding(0, 0, 0, 10)
            };
            _apps.Columns.Add("Aplicación", Theme.Px(300));
            _apps.Columns.Add("Catálogo", Theme.Px(90));
            _apps.Columns.Add("Estado", Theme.Px(150));
            _apps.Columns.Add("Instalada", Theme.Px(100));
            _apps.Columns.Add("Nota", Theme.Px(160));
            _apps.Resize += (s, e) => StretchLastColumn(_apps);
            // Doble clic en la fila = marcar/desmarcar, como en la lista antigua.
            _apps.MouseDoubleClick += (s, e) =>
            {
                var hit = _apps.HitTest(e.Location);
                if (hit.Item != null) hit.Item.Checked = !hit.Item.Checked;
            };

            var apply   = NewButton("Instalar seleccionadas", Theme.ButtonKind.Primary);
            var remove  = NewButton("Desinstalar", Theme.ButtonKind.Danger);
            var audit   = NewButton("Comprobar instaladas", Theme.ButtonKind.Secondary);
            var refresh = NewButton("Recargar catálogo", Theme.ButtonKind.Secondary);

            refresh.Click += async (s, e) => await RefreshApps();
            audit.Click   += async (s, e) => await Execute("apps", reportOnly: true);
            apply.Click   += async (s, e) => await InstallApps();
            remove.Click  += async (s, e) =>
            {
                var code = await Execute("apps", reportOnly: false, uninstall: true);
                if (code != ExitCancelled) await RefreshApps();
            };

            // Tres filas: texto (auto), lista (todo el resto), botones (auto).
            var grid = NewStack();
            grid.Dock = DockStyle.Fill;
            grid.AutoSize = false;
            grid.RowCount = 3;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(_appsHint, 0, 0);
            grid.Controls.Add(_apps, 0, 1);
            grid.Controls.Add(NewButtonRow(apply, remove, audit, refresh), 0, 2);

            page.Controls.Add(grid);
            return page;
        }

        /// <summary>
        /// Instalar lo marcado. Si algo ya está instalado, el motor lo saltaría
        /// ("ya instalado") y no habría forma de subir de versión: por eso aquí se
        /// pregunta qué hacer con lo que ya está, que es lo que hace falta para
        /// poner una versión más nueva.
        /// </summary>
        private async Task InstallApps()
        {
            var yaInstaladas = new List<string>();
            foreach (ListViewItem item in _apps.CheckedItems)
            {
                var row = item.Tag as AppRow;
                if (row != null && (row.Installed || row.Outdated)) yaInstaladas.Add(row.Name);
            }

            bool force = false;
            if (yaInstaladas.Count > 0)
            {
                var choice = Dialogs.Choice(this, "Ya están instaladas",
                    "Estas aplicaciones ya están en el equipo:\n\n  · " + string.Join("\n  · ", yaInstaladas) +
                    "\n\nPara poner una versión más nueva hay que reinstalarlas. La mayoría de instaladores " +
                    "actualizan encima sin problema; si el fabricante no lo permite, hay que quitarlas antes.",
                    new[] { "Reinstalar encima", "Desinstalar y volver a instalar", "Cancelar" });

                if (choice == 2) return;
                force = true;

                if (choice == 1)
                {
                    var codeUninstall = await Execute("apps", reportOnly: false, uninstall: true, keepLog: false);
                    if (codeUninstall == ExitCancelled) return;
                    await RefreshApps();
                    // La desinstalación puede dejar restos hasta el reinicio; se sigue
                    // igualmente y el instalador resuelve, pero el log ya avisó.
                }
            }

            var code = await Execute("apps", reportOnly: false, forceReinstall: force, keepLog: force);
            if (code != ExitCancelled) await RefreshApps();   // refleja lo instalado
        }

        private sealed class AppRow
        {
            public string Id, Name, Version, InstalledVersion;
            public bool Enabled, HasSource, Installed, Outdated;
        }

        // Consulta al catálogo + detección. Se hace en PowerShell (ConvertFrom-Json y
        // Test-AppInstalled del módulo) para no duplicar en el exe ni el parser JSON
        // ni la lógica de detección. Si la app está pero por debajo de minVersion,
        // Test-AppInstalled la da como "no instalada": se repite sin minVersion para
        // distinguir "falta" de "desactualizada".
        private const string AppsQuery =
            "param($Json) $c = $Json | ConvertFrom-Json; Get-InstalledPrograms -Refresh | Out-Null; " +
            "foreach ($a in $c.apps) { " +
            "  $d = Test-AppInstalled -App $a; $old = $false; $fv = ''; " +
            "  if (-not $d.Installed -and $a.detection.minVersion) { " +
            "    $tmp = $a | ConvertTo-Json -Depth 6 | ConvertFrom-Json; $tmp.detection.minVersion = ''; " +
            "    $d2 = Test-AppInstalled -App $tmp; if ($d2.Installed) { $old = $true; $fv = [string]$d2.Version } } " +
            "  [pscustomobject]@{ Id = [string]$a.id; Name = [string]$a.name; Version = [string]$a.version; Enabled = [bool]$a.enabled; " +
            "    HasSource = [bool]($a.source.url -or ([bool]$c.packageRepo -and [bool]$a.source.share)); " +
            "    Installed = [bool]$d.Installed; InstalledVersion = $(if ($d.Installed) { [string]$d.Version } else { $fv }); Outdated = $old } }";

        /// <summary>Lee el catálogo y comprueba qué hay instalado (solo registro, no toca nada).</summary>
        private async Task RefreshApps()
        {
            SetBusy(true, "Leyendo catálogo y comprobando aplicaciones...");
            var rows = new List<AppRow>();
            string origin = null, error = null;
            // Conservar lo marcado al recargar (tras instalar, por ejemplo).
            var checkedIds = new HashSet<string>(SelectedApps());

            await Task.Run(() =>
            {
                try
                {
                    var catalog = EmbeddedScripts.ReadCatalog(_args.ConfigPath, _args.SharePath, out origin);
                    var result = SharedHost().Invoke(AppsQuery, new Dictionary<string, object> { { "Json", catalog } });
                    foreach (var r in result)
                    {
                        if (r == null) continue;
                        rows.Add(new AppRow
                        {
                            Id        = Prop(r, "Id"),
                            Name      = Prop(r, "Name"),
                            Version   = Prop(r, "Version"),
                            Enabled   = PropBool(r, "Enabled"),
                            HasSource = PropBool(r, "HasSource"),
                            Installed = PropBool(r, "Installed"),
                            InstalledVersion = Prop(r, "InstalledVersion"),
                            Outdated  = PropBool(r, "Outdated")
                        });
                    }
                }
                catch (Exception ex) { error = ex.Message; }
            });

            _apps.BeginUpdate();
            _apps.Items.Clear();
            int installed = 0;
            foreach (var row in rows)
            {
                string estado; Color color;
                if (row.Installed)     { estado = "Instalada";      color = Theme.Ok; installed++; }
                else if (row.Outdated) { estado = "Desactualizada"; color = Theme.Warn; }
                else                   { estado = "No instalada";   color = Theme.TextMuted; }
                var nota = !row.HasSource ? "sin instalador (ficha pendiente)" : row.Enabled ? "" : "fuera del despliegue automático";
                var item = new ListViewItem(new[]
                {
                    row.Name,
                    string.IsNullOrEmpty(row.Version) || row.Version == "0.0.0" ? "–" : "v" + row.Version,
                    estado,
                    string.IsNullOrEmpty(row.InstalledVersion) ? (row.Installed ? "sí" : "–") : "v" + row.InstalledVersion,
                    nota
                }) { Tag = row, UseItemStyleForSubItems = false, Checked = checkedIds.Contains(row.Id) };
                item.SubItems[2].ForeColor = color;
                item.SubItems[4].ForeColor = row.HasSource ? Theme.TextMuted : Theme.Warn;
                _apps.Items.Add(item);
            }
            _apps.EndUpdate();
            StretchLastColumn(_apps);
            _appsLoaded = true;

            if (error != null)
            {
                _appsHint.Text = "No se pudo leer el catálogo: " + error;
                _appsHint.ForeColor = Theme.Danger;
            }
            else
            {
                _appsHint.Text = "Catálogo: " + origin + "   ·   " + installed + " de " + rows.Count + " instaladas. " +
                                 "Marca las que quieras instalar; Comprobar instaladas revisa todas si no marcas ninguna.";
                _appsHint.ForeColor = Theme.TextMuted;
            }

            SetBusy(false, error == null ? installed + " de " + rows.Count + " aplicaciones del catálogo instaladas." : "Error leyendo el catálogo.",
                    error == null ? StatusKind.Info : StatusKind.Error);
        }

        private string[] AllApps()
        {
            var ids = new List<string>();
            foreach (ListViewItem item in _apps.Items)
            {
                var row = item.Tag as AppRow;
                if (row != null) ids.Add(row.Id);
            }
            return ids.ToArray();
        }

        private string[] SelectedApps()
        {
            var ids = new List<string>();
            foreach (ListViewItem item in _apps.CheckedItems)
            {
                var row = item.Tag as AppRow;
                if (row != null) ids.Add(row.Id);
            }
            return ids.ToArray();
        }

        // -------------------------------------------------------------------
        //  Página Red (solo diagnóstico: no modifica nada)
        // -------------------------------------------------------------------
        private Panel BuildNetworkPage()
        {
            var page = NewPage();
            var stack = NewStack();

            // Etiqueta + número + pista en una fila que se parte si no cabe.
            var row = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true, Margin = new Padding(0, 4, 0, 4)
            };
            _pingCount = new NumericUpDown
            {
                Width = 70, Minimum = 4, Maximum = 500, Value = 50, Font = Theme.Body,
                Margin = new Padding(6, 0, 10, 0), BorderStyle = BorderStyle.FixedSingle
            };
            row.Controls.Add(new Label { Text = "Pings por destino:", AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, 5, 0, 0) });
            row.Controls.Add(_pingCount);
            row.Controls.Add(new Label
            {
                Text = "Más pings, medida más fiable. Con 10 basta para un vistazo.",
                AutoSize = true, ForeColor = Theme.TextMuted, Font = Theme.Body, Margin = new Padding(0, 5, 0, 0)
            });
            stack.Controls.Add(row);

            var run = NewButton("Ejecutar diagnóstico", Theme.ButtonKind.Primary);
            run.Click += async (s, e) => await Execute("network", reportOnly: true);
            stack.Controls.Add(NewButtonRow(run));

            page.Controls.Add(stack);
            return page;
        }

        // -------------------------------------------------------------------
        //  Página Firewall y bloqueos: tres bloques que llaman a
        //  Toolkit.Firewall.psm1 en el runspace compartido.
        //    1. Firewall de Windows: estado, "¿es el firewall?" y pausa de 5 min.
        //    2. Programas sin red: reglas de bloqueo del grupo 'Toolkit'.
        //    3. Filtro web por categorías (Chrome/Edge/Firefox por política + hosts).
        // -------------------------------------------------------------------
        private Panel BuildFirewallPage()
        {
            var page = NewPage();
            var stack = NewStack();
            stack.Padding = new Padding(16, 6, 16, 8);

            // --- 1. Firewall de Windows ---
            stack.Controls.Add(Theme.SectionLabel("Firewall de Windows"));
            stack.Controls.Add(Theme.Hint(
                "Escribe a dónde no conecta y pulsa Comprobar conexión. Pausar apaga el firewall 5 minutos para descartarlo; se reactiva solo."));

            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
            row.Controls.Add(new Label { Text = "Destino:", AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, 6, 6, 0) });
            _fwTarget = new TextBox { Width = 280, Font = Theme.Body, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 10, 0) };
            row.Controls.Add(_fwTarget);
            row.Controls.Add(new Label
            {
                Text = "Ejemplos: login.mypurecloud.com, pbx.empresa.com:5061",
                AutoSize = true, ForeColor = Theme.TextMuted, Font = Theme.Body, Margin = new Padding(0, 6, 0, 0)
            });
            stack.Controls.Add(row);

            var bTest   = SupportButton("Comprobar conexión", Theme.ButtonKind.Primary);
            var bState  = SupportButton("Estado del firewall");
            var bPause  = SupportButton("Pausar firewall 5 min", Theme.ButtonKind.Secondary);
            var bResume = SupportButton("Reactivar ahora");
            bTest.Click += async (s, e) =>
            {
                var target = (_fwTarget.Text ?? "").Trim();
                if (target.Length == 0) { Dialogs.Warn(this, "Comprobar conexión", "Escribe un destino: host, host:puerto o URL."); _fwTarget.Focus(); return; }
                await RunSupport("Comprobar conexión", "param($Target) Test-FirewallConnection -ComputerName $Target | Out-Null",
                    parameters: new Dictionary<string, object> { { "Target", target } });
            };
            bState.Click  += async (s, e) => await RunSupport("Estado del firewall", "Show-FirewallState -State (Get-FirewallState)");
            bPause.Click  += async (s, e) => await RunSupport("Pausar firewall", "Suspend-Firewall -Minutes 5 | Out-Null",
                "Se desactivará el firewall de Windows en todos los perfiles durante 5 minutos. Una tarea programada de SYSTEM lo reactiva sola " +
                "aunque cierres el toolkit; si no se puede crear la tarea, no se pausa.\n\nSolo para comprobar si el firewall es la causa: repite la prueba y pulsa Reactivar ahora.",
                "Pausar 5 min", danger: true);
            bResume.Click += async (s, e) => await RunSupport("Reactivar firewall", "Resume-Firewall | Out-Null");
            _fwTarget.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && bTest.Enabled) { e.SuppressKeyPress = true; bTest.PerformClick(); } };
            stack.Controls.Add(NewButtonRow(bTest, bState, bPause, bResume));

            // --- 2. Programas sin red ---
            stack.Controls.Add(Theme.SectionLabel("Bloquear programas"));
            stack.Controls.Add(Theme.Hint(
                "Impide que un programa use la red. Aquí solo salen los bloqueos creados con esta herramienta."));

            _fwRules = new ListView
            {
                View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body, Height = 120,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 4)
            };
            _fwRules.Columns.Add("Regla", Theme.Px(230));
            _fwRules.Columns.Add("Dirección", Theme.Px(80));
            _fwRules.Columns.Add("Estado", Theme.Px(90));
            _fwRules.Columns.Add("Programa", Theme.Px(300));
            _fwRules.Resize += (s, e) => StretchLastColumn(_fwRules);
            _fwRules.SelectedIndexChanged += (s, e) => UpdateFirewallButtons();
            stack.Controls.Add(_fwRules);

            var bBlock       = SupportButton("Bloquear programa...");
            _btnFwUnblock    = SupportButton("Quitar regla");
            _btnFwUnblockAll = SupportButton("Quitar todas", Theme.ButtonKind.Danger);
            var bRulesRef    = SupportButton("Actualizar lista");
            bBlock.Click += (s, e) => BlockProgram();
            _btnFwUnblock.Click += async (s, e) =>
            {
                if (_fwRules.SelectedItems.Count == 0) return;
                var name = (string)_fwRules.SelectedItems[0].Tag;
                await RunSupport("Quitar regla", "param($Name) Unblock-ProgramNetwork -Name $Name | Out-Null",
                    parameters: new Dictionary<string, object> { { "Name", name } });
                await RefreshFirewallRules();
            };
            _btnFwUnblockAll.Click += async (s, e) =>
            {
                await RunSupport("Quitar todas las reglas", "Remove-AllToolkitBlockRules | Out-Null",
                    "Se eliminarán todas las reglas de bloqueo creadas por el toolkit en este equipo. Las demás reglas del firewall no se tocan.", "Quitar todas", danger: true);
                await RefreshFirewallRules();
            };
            bRulesRef.Click += async (s, e) => await RefreshFirewallRules();
            stack.Controls.Add(NewButtonRow(bBlock, _btnFwUnblock, _btnFwUnblockAll, bRulesRef));

            // --- 3. Filtro web ---
            stack.Controls.Add(Theme.SectionLabel("Bloquear sitios web"));
            stack.Controls.Add(Theme.Hint(
                "Marca lo que quieras bloquear en Chrome, Edge y Firefox y pulsa Aplicar. Quitar filtro lo deja todo como estaba."));
            _wfCats = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0) };
            _wfCats.Controls.Add(new Label { Text = "Cargando categorías...", AutoSize = true, ForeColor = Theme.TextMuted, Font = Theme.Body });
            stack.Controls.Add(_wfCats);

            var row2 = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 4, 0, 0) };
            row2.Controls.Add(new Label { Text = "Otros dominios:", AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, 6, 6, 0) });
            _wfExtra = new TextBox { Width = 420, Font = Theme.Body, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 10, 0) };
            row2.Controls.Add(_wfExtra);
            row2.Controls.Add(new Label { Text = "separados por coma, sin https://", AutoSize = true, ForeColor = Theme.TextMuted, Font = Theme.Body, Margin = new Padding(0, 6, 0, 0) });
            stack.Controls.Add(row2);
            _wfHosts = Theme.Check("También en el archivo hosts (apps de escritorio; no solo navegadores)", true);
            stack.Controls.Add(_wfHosts);

            var bApply  = SupportButton("Aplicar filtro", Theme.ButtonKind.Primary);
            var bClear  = SupportButton("Quitar filtro", Theme.ButtonKind.Danger);
            var bWfInfo = SupportButton("Estado del filtro");
            bApply.Click  += (s, e) => ApplyWebFilter();
            bClear.Click  += async (s, e) =>
            {
                await RunSupport("Quitar filtro web", "Clear-WebFilter | Out-Null",
                    "Se quitarán los bloqueos del toolkit de Chrome, Edge, Firefox y el archivo hosts. Las entradas que no puso el toolkit (GPO) se conservan.", "Quitar filtro");
                await RefreshFirewallPage();
            };
            bWfInfo.Click += async (s, e) => await RunSupport("Estado del filtro", "param($Json) Show-WebFilterState -CatalogJson $Json | Out-Null",
                parameters: new Dictionary<string, object> { { "Json", CurrentCatalog() } });
            stack.Controls.Add(NewButtonRow(bApply, bClear, bWfInfo));

            page.Controls.Add(stack);
            UpdateFirewallButtons();
            return page;
        }

        private string CurrentCatalog()
        {
            string origin;
            return EmbeddedScripts.ReadCatalog(_args.ConfigPath, _args.SharePath, out origin);
        }

        private void UpdateFirewallButtons()
        {
            if (_btnFwUnblock == null) return;   // SetBusy antes de construir la página
            _btnFwUnblock.Enabled    = _fwRules.SelectedItems.Count > 0;
            _btnFwUnblockAll.Enabled = _fwRules.Items.Count > 0;
        }

        // Una sola consulta al runspace para las dos listas de la página: categorías
        // (con cuáles están activas ahora) y reglas del toolkit.
        private const string FirewallQuery =
            "param($Json) $st = Get-WebFilterState; $covered = @(); " +
            "foreach ($c in Get-WebFilterCategories -CatalogJson $Json) { " +
            "  $on = ($st.Categories -contains $c.id); if ($on) { $covered += $c.domains } " +
            "  [pscustomobject]@{ Kind = 'cat'; Id = [string]$c.id; Name = [string]$c.name; Count = @($c.domains).Count; Active = $on } } " +
            "[pscustomobject]@{ Kind = 'state'; Active = [bool]$st.Active; Extra = (@($st.Domains | Where-Object { $covered -notcontains $_ }) -join ', '); Hosts = ($st.HostsCount -gt 0) }; " +
            "foreach ($r in Get-ToolkitBlockRules) { [pscustomobject]@{ Kind = 'rule'; Name = [string]$r.Name; DisplayName = [string]$r.DisplayName; " +
            "  Direction = [string]$r.Direction; Enabled = [bool]$r.Enabled; Program = [string]$r.Program; Exists = [bool]$r.Exists } }";

        private async Task RefreshFirewallPage()
        {
            SetBusy(true, "Leyendo firewall y filtro web...");
            // Rellenar las listas mueve el foco y el panel se desplazaría solo: se conserva la posición.
            var pg = _pages[_pageFirewall];
            var scroll = pg.AutoScrollPosition;
            var cats = new List<PSObject>(); var rules = new List<PSObject>(); PSObject state = null;
            string error = null;
            await Task.Run(() =>
            {
                try
                {
                    foreach (var o in SharedHost().Invoke(FirewallQuery, new Dictionary<string, object> { { "Json", CurrentCatalog() } }))
                    {
                        if (o == null) continue;
                        switch (Prop(o, "Kind")) { case "cat": cats.Add(o); break; case "rule": rules.Add(o); break; case "state": state = o; break; }
                    }
                }
                catch (Exception ex) { error = ex.Message; }
            });

            _wfCats.SuspendLayout();
            _wfCats.Controls.Clear();
            foreach (var c in cats)
            {
                var chk = Theme.Check(Prop(c, "Name") + " (" + Prop(c, "Count") + ")", PropBool(c, "Active"));
                chk.Tag = Prop(c, "Id");
                chk.Margin = new Padding(0, 2, 18, 2);
                _wfCats.Controls.Add(chk);
            }
            _wfCats.ResumeLayout();
            if (state != null)
            {
                _wfExtra.Text = Prop(state, "Extra");
                if (PropBool(state, "Active")) _wfHosts.Checked = PropBool(state, "Hosts");
            }
            FillFirewallRules(rules);
            _fwLoaded = error == null;
            pg.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);

            var active = state != null && PropBool(state, "Active");
            SetBusy(false, error != null ? "Error leyendo el firewall: " + error
                                         : (active ? "Filtro web ACTIVO. " : "Sin filtro web. ") + rules.Count + " regla(s) del toolkit.",
                    error != null ? StatusKind.Error : StatusKind.Info);
            if (error != null) Dialogs.Warn(this, "Firewall", error);
        }

        private async Task RefreshFirewallRules()
        {
            var rules = new List<PSObject>();
            await Task.Run(() =>
            {
                try { foreach (var o in SharedHost().Invoke("Get-ToolkitBlockRules")) if (o != null) rules.Add(o); } catch { }
            });
            FillFirewallRules(rules);
        }

        private void FillFirewallRules(List<PSObject> rules)
        {
            _fwRules.BeginUpdate();
            _fwRules.Items.Clear();
            foreach (var r in rules)
            {
                var dir = Prop(r, "Direction") == "Outbound" ? "salida" : "entrada";
                var exists = r.Properties["Exists"] == null || PropBool(r, "Exists");
                var item = new ListViewItem(new[]
                {
                    Prop(r, "DisplayName"),
                    dir,
                    PropBool(r, "Enabled") ? "activa" : "desactivada",
                    Prop(r, "Program") + (exists ? "" : "  (no existe)")
                }) { Tag = Prop(r, "Name"), UseItemStyleForSubItems = false };
                if (!PropBool(r, "Enabled")) item.ForeColor = Theme.TextMuted;
                if (!exists) item.SubItems[3].ForeColor = Theme.Warn;
                _fwRules.Items.Add(item);
            }
            _fwRules.EndUpdate();
            StretchLastColumn(_fwRules);
            UpdateFirewallButtons();
        }

        private async void BlockProgram()
        {
            string path;
            using (var dlg = new OpenFileDialog
            {
                Title = "Programa al que cortar la red",
                Filter = "Programas (*.exe)|*.exe|Todos los archivos (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                CheckFileExists = true
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                path = dlg.FileName;
            }
            await RunSupport("Bloquear programa", "param($Path) Block-ProgramNetwork -Path $Path | Out-Null",
                "Se crearán dos reglas de bloqueo (entrada y salida) para:\n    " + path +
                "\n\nEl programa dejará de tener red al momento. Se quita desde esta misma lista.", "Bloquear",
                parameters: new Dictionary<string, object> { { "Path", path } });
            await RefreshFirewallRules();
        }

        private async void ApplyWebFilter()
        {
            var ids = new List<string>(); var names = new List<string>();
            foreach (Control c in _wfCats.Controls)
            {
                var chk = c as CheckBox;
                if (chk == null || !chk.Checked) continue;
                ids.Add((string)chk.Tag);
                var cut = chk.Text.LastIndexOf(" (");
                names.Add(cut > 0 ? chk.Text.Substring(0, cut) : chk.Text);
            }
            var extra = (_wfExtra.Text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                                              .Select(d => d.Trim()).Where(d => d.Length > 0).ToList();
            if (ids.Count == 0 && extra.Count == 0)
            {
                Dialogs.Warn(this, "Filtro web", "Marca al menos una categoría o escribe algún dominio.");
                return;
            }
            var what = (names.Count > 0 ? "Categorías: " + string.Join(", ", names) : "Sin categorías") +
                       (extra.Count > 0 ? "\nDominios: " + string.Join(", ", extra) : "");
            if (!Dialogs.Confirm(this, "Aplicar filtro web",
                what + "\n\nSe bloquearán en Chrome, Edge y Firefox" + (_wfHosts.Checked ? " y en el archivo hosts" : "") +
                ". Sustituye el filtro anterior del toolkit. Reversible con 'Quitar filtro'.", "Aplicar filtro")) return;

            await RunSupport("Aplicar filtro web",
                "param($Ids, $Domains, $Json, $NoHosts) Set-WebFilter -CategoryIds $Ids -Domains $Domains -CatalogJson $Json -NoHosts:$NoHosts | Out-Null",
                parameters: new Dictionary<string, object>
                {
                    { "Ids", ids.ToArray() }, { "Domains", extra.ToArray() }, { "Json", CurrentCatalog() }, { "NoHosts", !_wfHosts.Checked }
                });
            await RefreshFirewallPage();
        }

        // -------------------------------------------------------------------
        //  Página Soporte: utilidades de un clic para el técnico de L1.
        //  Cada botón llama a una función de Toolkit.Support.psm1 en el runspace
        //  compartido; no pasa por el orquestador porque son acciones sueltas.
        //  Todos los botones miden lo mismo para que formen una cuadrícula.
        // -------------------------------------------------------------------
        private const int SupportButtonWidth = 170;

        private Panel BuildSupportPage()
        {
            var page = NewPage();
            var t = NewActionTable();

            var pdf = Act("Informe PDF...", null, null, kind: Theme.ButtonKind.Primary);
            pdf.Click += async (s, e) => await ExportReport();
            AddAction(t, "Datos de este equipo", "Modelo, número de serie, memoria, disco y red.",
                Act("Ver datos", "Info del equipo", "Get-SupportSummary | Out-Null"), pdf);

            var net = Act("Revisar", null, null);
            net.Click += async (s, e) => await Execute("network", reportOnly: true);
            AddAction(t, "No hay Internet o va mal", "Reparar renueva la IP y el DNS. El reset completo exige reiniciar.",
                net,
                Act("Reparar red", "Reparar red", "Repair-Network | Out-Null",
                    "Se vaciará la caché DNS y se renovará la IP. La red puede cortarse unos segundos.", "Reparar red"),
                Act("Reset completo", "Reset de red", "Repair-Network -Deep | Out-Null",
                    "Se restablecerá toda la configuración de red de Windows (Winsock y TCP/IP). Si el equipo tiene una IP fija, apúntala antes: puede perderse.\n\nHabrá que reiniciar el equipo al terminar.", "Hacer el reset"));

            AddAction(t, "No se oye o no funciona el micrófono", "Dispositivos, servicios y permisos de audio.",
                Act("Revisar", "Audio y micrófono", "Test-AudioSetup | Out-Null"),
                Act("Reiniciar audio", "Reiniciar audio", "Restart-AudioServices | Out-Null",
                    "El sonido se corta unos segundos. Puede que haya que volver a abrir el softphone.", "Reiniciar audio"),
                Act("Permitir micrófono", "Permitir micrófono y cámara", "Enable-MediaConsent | Out-Null",
                    "Se permitirán el micrófono y la cámara a todos los usuarios y programas de este equipo.\n\nSe puede deshacer con Revertir, en la página Ubicación.", "Permitir"));

            AddAction(t, "La impresora no imprime", "Estado de las impresoras y trabajos atascados.",
                Act("Revisar", "Impresoras", "Get-PrinterReport | Out-Null"),
                Act("Vaciar cola", "Vaciar cola de impresión", "Clear-PrintQueue",
                    "Se eliminarán TODOS los trabajos pendientes de todas las impresoras de este equipo.", "Vaciar la cola"));

            AddAction(t, "El equipo va lento", "Qué programas consumen más. Limpiar libera espacio en disco.",
                Act("Revisar", "Procesos", "Get-TopProcesses | Out-Null"),
                Act("Limpiar temporales", "Limpiar temporales", "Clear-TempFiles | Out-Null",
                    "Se borrarán los archivos temporales de más de 1 día de todos los usuarios y de Windows, y se vaciará la papelera.", "Limpiar"));

            AddAction(t, "Se cierra o se reinicia solo", "Errores de las últimas 24 horas. Reparar tarda de 5 a 60 minutos.",
                Act("Revisar", "Errores recientes", "Get-RecentErrors | Out-Null"),
                Act("Reparar Windows", "Reparar archivos del sistema", "Repair-SystemFiles | Out-Null",
                    "Se comprobarán y repararán los archivos de Windows (SFC). Tarda de 5 a 20 minutos; si hay daños que SFC no puede arreglar, se usa DISM y puede llegar a una hora.\n\nNo cierres esta ventana mientras tanto.", "Empezar"));

            AddAction(t, "Windows no se actualiza", "Último parche, reinicio pendiente y actualizaciones que faltan.",
                Act("Revisar", "Windows Update", "Get-UpdateStatus | Out-Null"),
                Act("Buscar ahora", "Buscar actualizaciones", "Start-UpdateScan | Out-Null",
                    "Se buscarán actualizaciones (de 1 a 4 minutos) y se abrirá Windows Update para instalarlas.", "Buscar"));

            AddAction(t, "La hora está mal", "Una hora incorrecta impide iniciar sesión en muchas webs.",
                Act("Revisar", "Hora del sistema", "Get-TimeStatus | Out-Null"),
                Act("Sincronizar", "Sincronizar hora", "Sync-SystemTime | Out-Null"));

            // Desactivarlo es para instalar software corporativo que el analizador
            // bloquea, con el técnico delante. El módulo programa solo la reactivación.
            AddAction(t, "El antivirus bloquea una instalación", "Pausa Microsoft Defender 30 minutos. Se reactiva solo.",
                Act("Revisar", "Estado del antivirus", "Get-AntivirusStatus | Out-Null"),
                Act("Pausar 30 min", "Pausar antivirus", "Set-DefenderRealtime -Disable -ReenableAfterMinutes 30 | Out-Null",
                    "Se desactivará la protección en tiempo real de Microsoft Defender durante 30 minutos.\n\n" +
                    "Mientras tanto este equipo NO está protegido: instala solo software del catálogo.\n\n" +
                    "Se reactivará sola a los 30 minutos y también si el equipo se reinicia antes.", "Pausar 30 min", Theme.ButtonKind.Danger),
                Act("Reactivar", "Reactivar antivirus", "Set-DefenderRealtime -Enable | Out-Null"));

            AddAction(t, "El equipo se suspende solo", "Enchufado, no se suspenderá. La pantalla se apaga a los 15 minutos.",
                null,
                Act("No suspender", "No suspender", "Set-NoSleepPower | Out-Null",
                    "Enchufado a la corriente, el equipo no se suspenderá ni hibernará; la pantalla se apaga a los 15 min.\nSe desactiva la hibernación (libera varios GB).", "Aplicar"));

            AddAction(t, "Reiniciar el equipo", "El usuario ve un aviso y tiene 60 segundos para guardar.",
                null,
                Act("Reiniciar", "Reiniciar equipo", "Restart-ComputerDelayed -Seconds 60 | Out-Null",
                    "El equipo se reiniciará en 60 segundos. El usuario verá un aviso con la cuenta atrás.\n\nSe puede parar con Cancelar reinicio antes de que venza.", "Reiniciar en 60 s", Theme.ButtonKind.Danger),
                Act("Cancelar reinicio", "Cancelar reinicio", "Restart-ComputerDelayed -Cancel | Out-Null"));

            page.Controls.Add(t);
            return page;
        }

        // -------------------------------------------------------------------
        //  Página Carpetas compartidas. "Le quité el acceso y sigue entrando":
        //  la contraseña guardada está en el equipo que entra; la sesión abierta,
        //  en el que comparte. Una fila para cada equipo.
        // -------------------------------------------------------------------
        private Panel BuildSharesPage()
        {
            var page = NewPage();
            var t = NewActionTable();

            var forget = Act("Olvidar...", null, null, kind: Theme.ButtonKind.Primary);
            forget.Click += async (s, e) => await ForgetShares();
            AddAction(t, "Este equipo entra sin pedir contraseña",
                "Úsalo en el equipo de la persona que entra. Borra la contraseña guardada, las unidades de red y las conexiones abiertas de los servidores que elijas.",
                Act("Ver guardadas", "Accesos guardados", "Show-SavedShareAccess"), forget);

            AddAction(t, "Le quité el permiso y sigue dentro",
                "Úsalo en el equipo que comparte la carpeta. Primero quita el permiso; después desconecta a todos para que se aplique.",
                Act("Ver conectados", "Quién entra a este equipo", "Show-ShareServerReport"),
                Act("Desconectar a todos", "Desconectar a todos", "Close-ShareSession | Out-Null",
                    "Se cerrarán todas las conexiones abiertas a las carpetas compartidas de ESTE equipo. Quien tenga un archivo abierto puede perder lo no guardado.\n\n" +
                    "Al volver a entrar se aplican los permisos actuales: quita antes el acceso a quien no deba entrar.", "Desconectar", Theme.ButtonKind.Danger));

            page.Controls.Add(t);
            return page;
        }

        /// <summary>Tabla de problemas: texto a la izquierda y hasta tres botones alineados en columnas (el primero siempre es el de solo mirar).</summary>
        private static TableLayoutPanel NewActionTable()
        {
            var t = NewStack();
            t.Padding = new Padding(16, 4, 16, 8);
            t.ColumnCount = 4;
            for (int i = 0; i < 3; i++) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return t;
        }

        private static void AddAction(TableLayoutPanel t, string title, string description, params Button[] buttons)
        {
            int row = t.RowCount++;
            var text = new TableLayoutPanel
            {
                ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 6, 12, 7)
            };
            text.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            text.Controls.Add(new Label { Text = title, AutoSize = true, Font = Theme.BodyBold, ForeColor = Theme.Text, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0) });
            text.Controls.Add(new Label { Text = description, AutoSize = true, Font = Theme.Small, ForeColor = Theme.TextMuted, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 1, 0, 0) });
            t.Controls.Add(text, 0, row);
            for (int i = 0; i < buttons.Length; i++)
            {
                if (buttons[i] == null) continue;
                buttons[i].Anchor = AnchorStyles.None;
                buttons[i].Margin = new Padding(8, 0, 0, 0);
                buttons[i].AccessibleName = buttons[i].Text + ": " + title;   // hay varios "Revisar"
                t.Controls.Add(buttons[i], i + 1, row);
            }
            var line = new Panel { Height = 1, BackColor = Theme.BorderSoft, Dock = DockStyle.Top, Margin = new Padding(0) };
            t.Controls.Add(line, 0, t.RowCount++);
            t.SetColumnSpan(line, 4);
        }

        /// <summary>Botón de una fila. Con <paramref name="script"/> lo ejecuta, pidiendo antes <paramref name="confirm"/> si lo hay.</summary>
        private Button Act(string text, string title, string script, string confirm = null, string okText = "Continuar",
                           Theme.ButtonKind kind = Theme.ButtonKind.Secondary)
        {
            var b = SupportButton(text, kind, 144);
            if (script != null)
                b.Click += async (s, e) => await RunSupport(title, script, confirm, okText, danger: kind == Theme.ButtonKind.Danger);
            return b;
        }

        /// <summary>
        /// Pide los datos de cabecera y genera el informe. Al terminar lo abre: el
        /// técnico lo quiere para adjuntarlo al ticket, no para buscarlo en disco.
        /// </summary>
        private async Task ExportReport()
        {
            string ticket, tecnico, notas, formato;
            using (var dlg = new ReportDialog())
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ticket = dlg.Ticket; tecnico = dlg.Tecnico; notas = dlg.Notas; formato = dlg.Formato;
            }

            var path = await RunSupport("Informe para el ticket",
                "param($Root, $Formato, $Ticket, $Tecnico, $Notas) " +
                "Export-SupportReport -Root $Root -Format $Formato -Ticket $Ticket -Tecnico $Tecnico -Notas $Notas",
                parameters: new Dictionary<string, object>
                {
                    { "Root", _args.Root }, { "Formato", formato },
                    { "Ticket", ticket }, { "Tecnico", tecnico }, { "Notas", notas }
                });

            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
        }

        /// <summary>
        /// Lista los servidores con acceso guardado, deja marcar cuáles y los olvida.
        /// Se elige por servidor: borrar todo el Administrador de credenciales se
        /// llevaría también las sesiones de Office, Git o escritorio remoto.
        /// </summary>
        private async Task ForgetShares()
        {
            SetBusy(true, "Buscando accesos guardados...");
            var rows = new List<string[]>();
            string error = null;
            await Task.Run(() =>
            {
                try
                {
                    foreach (var o in SharedHost().Invoke("Get-SavedShareAccess"))
                        if (o != null)
                            rows.Add(new[] { Prop(o, "Server"), PropBool(o, "SavedPassword") ? Prop(o, "User") : "(no guardada)", Prop(o, "Links") });
                }
                catch (PipelineStoppedException) { error = "Cancelado."; }
                catch (Exception ex) { error = ex.Message; }
            });
            SetBusy(false, error ?? rows.Count + " servidor(es) con acceso guardado.", error != null ? StatusKind.Error : StatusKind.Info);
            if (error != null) { Dialogs.Warn(this, "Olvidar contraseñas", error); return; }

            string[] servers;
            using (var dlg = new ForgetSharesDialog(rows))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                servers = dlg.Servers;
            }
            await RunSupport("Olvidar contraseñas", "param($Servers) Clear-SavedShareAccess -Servers $Servers | Out-Null",
                "Se olvidará todo el acceso a:\n    " + string.Join("\n    ", servers) + "\n\n" +
                "Se borran la contraseña guardada, las unidades de red y las conexiones abiertas. Guarda antes los archivos abiertos desde esas carpetas.\n\n" +
                "Si Windows mantiene viva la conexión, se reinicia su servicio de red y las demás carpetas compartidas se cortan unos segundos.",
                "Olvidar", danger: true, parameters: new Dictionary<string, object> { { "Servers", servers } });
        }

        private Button SupportButton(string text, Theme.ButtonKind kind = Theme.ButtonKind.Secondary, int width = SupportButtonWidth)
        {
            var b = Theme.MakeButton(text, kind, width);
            _actionButtons.Add(b);
            return b;
        }

        private void ShowAbout()
        {
            using (var dlg = new AboutDialog()) dlg.ShowDialog(this);
        }

        /// <summary>
        /// Ejecuta una acción de soporte en el runspace compartido. Con <paramref name="confirm"/>
        /// pide confirmación antes (para las que cambian algo). Devuelve el último
        /// valor de salida como texto (lo usa el reporte para abrir el archivo).
        /// </summary>
        private async Task<string> RunSupport(string title, string script, string confirm = null, string okText = "Continuar",
                                              bool danger = false, IDictionary<string, object> parameters = null)
        {
            if (confirm != null && !Dialogs.Confirm(this, title, confirm, okText, danger)) return null;

            SetBusy(true, title + "...");
            _log.Clear();
            string last = null, error = null;
            bool cancelled = false;

            await Task.Run(() =>
            {
                try
                {
                    var res = SharedHost().Invoke(script, parameters);
                    if (res != null && res.Count > 0 && res[res.Count - 1] != null)
                        last = res[res.Count - 1].BaseObject?.ToString();
                }
                catch (PipelineStoppedException) { cancelled = true; }
                catch (Exception ex) { error = ex.Message; }
            });

            if (cancelled)
            {
                Append(LogLevel.Warn, "Cancelado por el técnico.");
                SetBusy(false, title + ": cancelado.", StatusKind.Warn);
            }
            else if (error != null)
            {
                Append(LogLevel.Error, "ERROR: " + error);
                SetBusy(false, title + ": error. Mira el resultado.", StatusKind.Error);
            }
            else
            {
                SetBusy(false, title + ": terminado.");
            }
            return last;
        }

        // -------------------------------------------------------------------
        //  Página Usuarios
        // -------------------------------------------------------------------
        private Panel BuildUsersPage()
        {
            var page = NewPage();
            page.AutoScroll = false;

            _users = new ListView
            {
                Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                MultiSelect = false, HideSelection = false, GridLines = false,
                BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body, Margin = new Padding(0)
            };
            _users.Columns.Add("Usuario", Theme.Px(150));
            _users.Columns.Add("Estado", Theme.Px(110));
            _users.Columns.Add("Admin", Theme.Px(55));
            _users.Columns.Add("Contraseña", Theme.Px(100));
            _users.Columns.Add("Último inicio", Theme.Px(115));
            _users.Columns.Add("Sesión", Theme.Px(65));
            _users.Columns.Add("Perfil", Theme.Px(160));
            _users.SelectedIndexChanged += (s, e) => UpdateUserButtons();
            _users.DoubleClick += (s, e) => { if (_btnUserPwd.Enabled) ChangePassword(); };
            // La última columna absorbe el ancho sobrante para no dejar un hueco gris.
            _users.Resize += (s, e) => StretchLastColumn(_users);

            // Botonera vertical: los botones se apilan y comparten anchura.
            var side = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, Width = 190,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom,   // alto = el de la fila; si no cabe, scroll
                AutoScroll = true, Margin = new Padding(10, 0, 0, 0)
            };
            Func<string, Theme.ButtonKind, Button> mk = (text, kind) =>
            {
                var b = Theme.MakeButton(text, kind, 180);
                b.Margin = new Padding(0, 0, 0, 6);
                return b;
            };
            _btnUsersRefresh = mk("Actualizar lista", Theme.ButtonKind.Secondary);
            _btnUserNew      = mk("Nuevo usuario...", Theme.ButtonKind.Primary);
            _btnUserPwd      = mk("Cambiar contraseña...", Theme.ButtonKind.Secondary);
            _btnUserNoPwd    = mk("Quitar contraseña", Theme.ButtonKind.Secondary);
            _btnUserToggle   = mk("Deshabilitar", Theme.ButtonKind.Secondary);
            _btnUserDelete   = mk("Eliminar usuario", Theme.ButtonKind.Danger);

            _btnUsersRefresh.Click += async (s, e) => await RefreshUsers();
            _btnUserNew.Click      += (s, e) => CreateUser();
            _btnUserPwd.Click      += (s, e) => ChangePassword();
            _btnUserNoPwd.Click    += (s, e) => ClearPassword();
            _btnUserToggle.Click   += (s, e) => ToggleEnabled();
            _btnUserDelete.Click   += (s, e) => DeleteUser();

            side.Controls.AddRange(new Control[] { _btnUsersRefresh, _btnUserNew, _btnUserPwd, _btnUserNoPwd, _btnUserToggle, _btnUserDelete });

            // Dos columnas: la lista se lleva todo el ancho, la botonera lo justo.
            var host = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(16, 12, 16, 12) };
            host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            host.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            host.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            host.Controls.Add(_users, 0, 0);
            host.Controls.Add(side, 1, 0);
            page.Controls.Add(host);

            UpdateUserButtons();
            return page;
        }

        private UserRow SelectedUser()
        {
            if (_users.SelectedItems.Count == 0) return null;
            return _users.SelectedItems[0].Tag as UserRow;
        }

        private void UpdateUserButtons()
        {
            var u = SelectedUser();
            var any = u != null;
            _btnUserPwd.Enabled    = any;
            _btnUserNoPwd.Enabled  = any && u.PasswordRequired;
            _btnUserToggle.Enabled = any && !u.IsCurrentUser;
            _btnUserToggle.Text    = (any && !u.Enabled) ? "Habilitar" : "Deshabilitar";
            _btnUserDelete.Enabled = any && !u.BuiltIn && !u.IsCurrentUser && !u.SessionOpen;
        }

        private async Task RefreshUsers()
        {
            SetBusy(true, "Leyendo cuentas locales...");
            var rows = new List<UserRow>();
            string error = null;

            await Task.Run(() =>
            {
                try
                {
                    foreach (var o in SharedHost().Invoke("Get-LocalUserInventory"))
                        if (o != null) rows.Add(ToRow(o));
                }
                catch (Exception ex) { error = ex.Message; }
            });

            _users.BeginUpdate();
            _users.Items.Clear();
            foreach (var u in rows)
            {
                var estado = u.LockedOut ? "Bloqueada" : (u.Enabled ? "Activa" : "Deshabilitada");
                var item = new ListViewItem(new[]
                {
                    u.Name + (u.IsCurrentUser ? "  (actual)" : ""),
                    estado,
                    u.IsAdmin ? "Sí" : "",
                    u.PasswordRequired ? "requerida" : "sin contraseña",
                    u.LastLogon,
                    u.SessionOpen ? "abierta" : (u.HasProfile ? "perfil" : "–"),
                    u.ProfilePath ?? ""
                }) { Tag = u, UseItemStyleForSubItems = false };
                if (u.BuiltIn)       item.ForeColor = Theme.TextMuted;
                else if (!u.Enabled) item.ForeColor = Theme.TextMuted;
                if (u.IsCurrentUser) item.Font = Theme.BodyBold;
                if (u.LockedOut)     item.SubItems[1].ForeColor = Theme.Danger;
                if (!u.PasswordRequired && !u.BuiltIn) item.SubItems[3].ForeColor = Theme.Warn;
                if (u.SessionOpen)   item.SubItems[5].ForeColor = Theme.Ok;
                _users.Items.Add(item);
            }
            _users.EndUpdate();
            _usersLoaded = true;
            UpdateUserButtons();

            SetBusy(false, error != null ? "Error leyendo cuentas: " + error : rows.Count + " cuenta(s) local(es).",
                    error != null ? StatusKind.Error : StatusKind.Info);
            if (error != null) Dialogs.Warn(this, "Usuarios", error);
        }

        private static UserRow ToRow(PSObject o)
        {
            var r = new UserRow
            {
                Name             = Prop(o, "Name"),
                FullName         = Prop(o, "FullName"),
                Sid              = Prop(o, "Sid"),
                ProfilePath      = Prop(o, "ProfilePath"),
                Enabled          = PropBool(o, "Enabled"),
                LockedOut        = PropBool(o, "LockedOut"),
                IsAdmin          = PropBool(o, "IsAdmin"),
                PasswordRequired = PropBool(o, "PasswordRequired"),
                BuiltIn          = PropBool(o, "BuiltIn"),
                SessionOpen      = PropBool(o, "SessionOpen"),
                IsCurrentUser    = PropBool(o, "IsCurrentUser"),
                HasProfile       = PropBool(o, "HasProfile")
            };
            var ll = o.Properties["LastLogon"];
            r.LastLogon = (ll != null && ll.Value is DateTime) ? ((DateTime)ll.Value).ToString("yyyy-MM-dd HH:mm") : "nunca";
            return r;
        }

        private static string Prop(PSObject o, string name)
        {
            var p = o.Properties[name];
            return (p == null || p.Value == null) ? "" : p.Value.ToString();
        }

        private static bool PropBool(PSObject o, string name)
        {
            var p = o.Properties[name];
            return p != null && p.Value is bool && (bool)p.Value;
        }

        private async void ChangePassword()
        {
            var u = SelectedUser(); if (u == null) return;
            using (var dlg = new PasswordDialog("Cambiar contraseña", u.Name))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                await RunUserAction("Cambiando contraseña de " + u.Name + "...",
                    "param($Name, $Password) Set-LocalUserPassword -Name $Name -Password $Password",
                    new Dictionary<string, object> { { "Name", u.Name }, { "Password", dlg.Password } });
            }
        }

        private async void ClearPassword()
        {
            var u = SelectedUser(); if (u == null) return;
            if (!Dialogs.Confirm(this, "Quitar contraseña",
                "La cuenta '" + u.Name + "' quedará sin contraseña: cualquiera podrá iniciar sesión en este equipo con ella.\n\n" +
                "Windows no permite usar cuentas sin contraseña por red ni por escritorio remoto.",
                "Quitar contraseña", danger: true)) return;
            await RunUserAction("Quitando contraseña de " + u.Name + "...",
                "param($Name) Clear-LocalUserPassword -Name $Name",
                new Dictionary<string, object> { { "Name", u.Name } });
        }

        private async void ToggleEnabled()
        {
            var u = SelectedUser(); if (u == null) return;
            var fn = u.Enabled ? "Disable-LocalUserAccount" : "Enable-LocalUserAccount";
            await RunUserAction((u.Enabled ? "Deshabilitando " : "Habilitando ") + u.Name + "...",
                "param($Name) " + fn + " -Name $Name",
                new Dictionary<string, object> { { "Name", u.Name } });
        }

        private async void DeleteUser()
        {
            var u = SelectedUser(); if (u == null) return;
            var text = "Se va a eliminar la cuenta '" + u.Name + "'. Esta acción no se puede deshacer.";
            bool removeProfile = false;
            if (u.HasProfile)
            {
                var r = Dialogs.Choice(this, "Eliminar usuario",
                    text + "\n\nLa cuenta tiene carpeta de perfil:\n    " + u.ProfilePath,
                    new[] { "Eliminar cuenta y carpeta", "Solo la cuenta", "Cancelar" }, Dialogs.Kind.Warning, dangerPrimary: true);
                if (r == 2) return;
                removeProfile = (r == 0);
            }
            else
            {
                if (!Dialogs.Confirm(this, "Eliminar usuario", text, "Eliminar cuenta", danger: true)) return;
            }
            await RunUserAction("Eliminando " + u.Name + "...",
                "param($Name, $RemoveProfile) Remove-LocalUserAccount -Name $Name -RemoveProfile:$RemoveProfile",
                new Dictionary<string, object> { { "Name", u.Name }, { "RemoveProfile", removeProfile } });
        }

        private async void CreateUser()
        {
            using (var dlg = new NewUserDialog())
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                await RunUserAction("Creando " + dlg.UserName + "...",
                    "param($Name, $Password, $FullName, $NoPassword, $Administrator, $NeverExpires) " +
                    "New-LocalUserAccount -Name $Name -Password $Password -FullName $FullName " +
                    "-NoPassword:$NoPassword -Administrator:$Administrator -PasswordNeverExpires:$NeverExpires",
                    new Dictionary<string, object>
                    {
                        { "Name", dlg.UserName }, { "Password", dlg.Password }, { "FullName", dlg.FullName },
                        { "NoPassword", dlg.NoPassword }, { "Administrator", dlg.Administrator },
                        { "NeverExpires", dlg.PasswordNeverExpires }
                    });
            }
        }

        /// <summary>
        /// Ejecuta una acción de Toolkit.Users.psm1. Todas devuelven {Success, Message}
        /// en vez de lanzar, para que el error llegue al técnico en claro.
        /// </summary>
        private async Task RunUserAction(string busyText, string script, Dictionary<string, object> parameters)
        {
            SetBusy(true, busyText);
            bool success = false;
            string message = "Sin respuesta del módulo.";

            await Task.Run(() =>
            {
                try
                {
                    var res = SharedHost().Invoke(script, parameters);
                    var r = res.FirstOrDefault(x => x != null && x.Properties["Success"] != null);
                    if (r != null)
                    {
                        success = PropBool(r, "Success");
                        message = Prop(r, "Message");
                    }
                }
                catch (PipelineStoppedException) { message = "Cancelado."; }
                catch (Exception ex) { message = ex.Message; }
            });

            SetBusy(false, message, success ? StatusKind.Ok : StatusKind.Warn);
            if (!success) Dialogs.Warn(this, "Usuarios", message);

            await RefreshUsers();
        }

        // -------------------------------------------------------------------
        //  Construcción de páginas
        // -------------------------------------------------------------------
        // Layout fluido: nada de coordenadas fijas. Cada página es una pila vertical
        // (TableLayoutPanel de una columna) que se adapta al ancho; si el alto no
        // alcanza, la página muestra scroll en vez de recortar.

        private static Panel NewPage() =>
            new Panel { BackColor = Theme.Surface, AutoScroll = true, Padding = new Padding(0) };

        private static TableLayoutPanel NewStack()
        {
            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Padding = new Padding(16, 14, 16, 6)
            };
            // Columna al 100 %: es lo que permite que las etiquetas se ajusten al ancho.
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            return t;
        }

        /// <summary>Botón de acción de una página: se registra para bloquearse mientras hay algo en curso.</summary>
        private Button NewButton(string text, Theme.ButtonKind kind)
        {
            var b = Theme.MakeButton(text, kind);
            _actionButtons.Add(b);
            return b;
        }

        /// <summary>Fila de botones que pasa a varias líneas cuando la ventana es estrecha.</summary>
        private static FlowLayoutPanel NewButtonRow(params Button[] buttons)
        {
            var row = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 6, 0, 0)
            };
            row.Controls.AddRange(buttons);
            return row;
        }

        private static void StretchLastColumn(ListView list)
        {
            if (list.Columns.Count == 0) return;
            int used = 0;
            for (int i = 0; i < list.Columns.Count - 1; i++) used += list.Columns[i].Width;
            // La última columna se lleva el sobrante; si no hay sobrante, se queda en
            // su mínimo y aparece el scroll horizontal (solo con la ventana muy estrecha).
            var last = list.Columns[list.Columns.Count - 1];
            var free = list.ClientSize.Width - used;
            last.Width = Math.Max(free, Theme.Px(80));
        }

        // -------------------------------------------------------------------
        //  Ejecución de módulos (orquestador embebido)
        // -------------------------------------------------------------------

        /// <summary>
        /// Botón Activar ubicación: aplica todo (servicio, interruptor, consentimiento,
        /// políticas, navegadores) y, si fue bien, encadena la comprobación del check-in
        /// para que el técnico vea el veredicto final sin pulsar nada más.
        /// </summary>
        private async void ActivateLocation()
        {
            var code = await Execute("location", reportOnly: false);
            if (code == Program.ExitRebootNeeded)
            {
                if (Dialogs.Confirm(this, "Hay que reiniciar el equipo",
                    "La ubicación quedó configurada, pero el servicio de Windows está atascado y no se pudo levantar.\n\n" +
                    "Al volver, pulsa Comprobar check-in Zoho. Si reinicias ahora, el usuario tendrá 60 segundos para guardar; " +
                    "se puede parar con Cancelar reinicio, en Soporte.",
                    "Reiniciar en 60 s", danger: true, cancelText: "Más tarde"))
                    await RunSupport("Reiniciar equipo", "Restart-ComputerDelayed -Seconds 60 | Out-Null");
                return;
            }
            if (code != 0) return;   // cancelado o fallo: ya se avisó

            Append(LogLevel.Info, "");
            Append(LogLevel.Info, "Ubicación activada. Comprobando ahora que el check-in de Zoho funciona...");
            await Execute("location", reportOnly: true, checkIn: true, keepLog: true);
        }

        private const int ExitCancelled = -1;

        /// <summary>
        /// Ejecuta UN módulo del orquestador con las opciones de su página.
        /// Devuelve el código de salida (o ExitCancelled si el usuario no confirmó).
        /// </summary>
        private async Task<int> Execute(string module, bool reportOnly, bool checkIn = false, bool keepLog = false,
                                        bool forceReinstall = false, bool uninstall = false)
        {
            string[] apps = null;
            if (module == "apps")
            {
                apps = SelectedApps();
                // Comprobar sin nada marcado = comprobar todas; instalar y desinstalar sí exigen marcar.
                if (apps.Length == 0 && reportOnly) apps = AllApps();
                if (apps.Length == 0)
                {
                    Dialogs.Info(this, "Aplicaciones",
                        uninstall ? "Marca las aplicaciones que quieras desinstalar." : "Marca las aplicaciones que quieras instalar.");
                    return ExitCancelled;
                }
                // Fichas sin instalador (url y share vacíos): mejor avisar aquí que
                // fallar en el orquestador con "sin origen válido". Al desinstalar no
                // importa: el comando sale del registro del equipo, no del catálogo.
                if (!reportOnly && !uninstall)
                {
                    var pending = new List<string>();
                    foreach (ListViewItem item in _apps.CheckedItems)
                    {
                        var row = item.Tag as AppRow;
                        if (row != null && !row.HasSource) pending.Add(row.Name);
                    }
                    if (pending.Count > 0)
                    {
                        Dialogs.Warn(this, "Sin instalador",
                            "Estas fichas del catálogo no tienen instalador (ni URL ni share):\n\n  · " + string.Join("\n  · ", pending) +
                            "\n\nHay que conseguir el instalador, generar la ficha con scripts\\tools\\New-AppFicha.ps1 y recompilar. " +
                            "Mientras tanto solo se pueden comprobar.");
                        return ExitCancelled;
                    }
                }
            }

            if (!reportOnly)
            {
                string title, what, ok;
                switch (module)
                {
                    case "location":
                        title = "Activar ubicación"; ok = "Activar";
                        what = "Se va a activar la ubicación en este equipo (servicio, registro y políticas)." +
                               (_chkLockDown.Checked ? "\nEl usuario NO podrá desactivarla desde Configuración." : "") +
                               (_chkBrowsers.Checked ? "\nChrome, Edge y Firefox entregarán la ubicación a los sitios sin preguntar." : "") +
                               "\n\nLos cambios de registro quedan registrados y son reversibles con 'Revertir'.";
                        break;
                    case "apps":
                        if (uninstall)
                        {
                            title = "Desinstalar aplicaciones"; ok = "Desinstalar";
                            what = "Se van a quitar de este equipo:\n\n  · " + string.Join("\n  · ", apps) +
                                   "\n\nSe usa la desinstalación silenciosa del fabricante. Si alguna no la tiene, " +
                                   "se abrirá su desinstalador para completarlo en pantalla.\n\n" +
                                   "Esto NO se deshace con 'Revertir'.";
                        }
                        else
                        {
                            title = "Instalar aplicaciones"; ok = forceReinstall ? "Reinstalar" : "Instalar";
                            what = (forceReinstall ? "Se van a (re)instalar en silencio:\n\n  · " : "Se van a instalar en silencio:\n\n  · ") +
                                   string.Join("\n  · ", apps) +
                                   (forceReinstall ? "\n\nLas que ya estén se instalarán encima para subir de versión." : "") +
                                   "\n\nLa instalación de aplicaciones NO se deshace con 'Revertir'.";
                        }
                        break;
                    default:
                        title = "Confirmar"; ok = "Continuar";
                        what = "Se va a ejecutar el módulo '" + module + "'.";
                        break;
                }
                if (!Dialogs.Confirm(this, title, what, ok)) return ExitCancelled;
            }

            // Las opciones se leen aquí, en el hilo de la UI, antes de irse al hilo de trabajo.
            var options = BuildRunOptions(module, reportOnly, checkIn, apps);
            options.ForceReinstall = forceReinstall;
            options.UninstallApps  = uninstall;
            // El técnico está delante: si algo no tiene desinstalación silenciosa,
            // mejor abrir su desinstalador que rendirse.
            options.AllowInteractive = uninstall;

            SetBusy(true, checkIn ? "Comprobando el check-in de Zoho..."
                        : uninstall ? "Desinstalando..."
                        : reportOnly ? "Auditando..." : "Aplicando cambios...");
            if (!keepLog) _log.Clear();

            var exitCode = await RunModule(options);

            if (exitCode == ScriptHost.ExitCancelled)
            {
                SetBusy(false, "Cancelado.", StatusKind.Warn);
                return exitCode;
            }

            var verdict = checkIn
                ? (exitCode == 0 ? "Check-in de Zoho: el equipo está listo." : "Check-in de Zoho: NO va a funcionar todavía.")
                : DescribeExit(exitCode);
            var ok2 = exitCode == 0 || exitCode == Program.ExitRebootNeeded;
            SetBusy(false, verdict, ok2 ? (exitCode == Program.ExitRebootNeeded ? StatusKind.Warn : StatusKind.Ok) : StatusKind.Error);

            if (!ok2)
            {
                Dialogs.Warn(this, checkIn ? "Check-in de Zoho" : "Resultado", verdict + "\n\nMira el resultado para el detalle.");
            }
            return exitCode;
        }

        private RunOptions BuildRunOptions(string module, bool reportOnly, bool checkIn, string[] apps)
        {
            return new RunOptions
            {
                Modules     = new[] { module },
                Apps        = apps,
                SharePath   = _args.SharePath,
                Root        = _args.Root,
                ReportOnly  = reportOnly,
                Silent      = false,
                NoLockDown  = !_chkLockDown.Checked,
                NoBrowsers  = !_chkBrowsers.Checked,
                CheckIn     = checkIn,
                GetPosition = _chkGetPosition.Checked,
                PingCount   = (int)_pingCount.Value,
                // El técnico está delante: no tiene sentido aplazar a la ventana nocturna.
                IgnoreMaintenanceWindow = true
            };
        }

        /// <summary>Ejecuta el orquestador con esas opciones en el runspace compartido. Sin UI: quien llama pone estado y confirmaciones.</summary>
        private Task<int> RunModule(RunOptions options)
        {
            return Task.Run(() =>
            {
                try
                {
                    string origin;
                    options.CatalogJson = EmbeddedScripts.ReadCatalog(_args.ConfigPath, _args.SharePath, out origin);
                    Append(LogLevel.Debug, "Catálogo: " + origin);
                    // Runspace compartido: no se paga el arranque (runspace + módulos) en cada clic.
                    return SharedHost().Run(options);
                }
                catch (Exception ex)
                {
                    Append(LogLevel.Error, "ERROR: " + ex.Message);
                    return Program.ExitGeneric;
                }
            });
        }

        // -------------------------------------------------------------------
        //  Alta de puesto: todo lo que un equipo nuevo necesita, en un clic.
        //  Orquesta lo que ya existe (ubicación, micro/cámara, energía, hora,
        //  apps del catálogo, check-in y reporte); cada paso es opcional.
        // -------------------------------------------------------------------
        private CheckBox _stLocation, _stMedia, _stPower, _stTime, _stApps, _stCheckIn, _stReport;

        private Panel BuildSetupPage()
        {
            var page = NewPage();
            var stack = NewStack();

            _stLocation = Theme.Check("Activar la ubicación (servicio, políticas, todos los usuarios y navegadores; con las opciones de la página Ubicación)", true);
            _stMedia    = Theme.Check("Permitir micrófono y cámara para todos los usuarios y apps de escritorio", true);
            _stPower    = Theme.Check("No suspender el equipo con corriente (la pantalla se apaga a los 15 min)", true);
            _stTime     = Theme.Check("Sincronizar la hora", true);
            _stApps     = Theme.Check("Instalar las aplicaciones activas en el catálogo que falten", true);
            _stCheckIn  = Theme.Check("Comprobar el check-in de Zoho al terminar", true);
            _stReport   = Theme.Check("Generar el informe PDF del equipo y abrir la carpeta", true);
            foreach (var c in new[] { _stLocation, _stMedia, _stPower, _stTime, _stApps, _stCheckIn, _stReport }) stack.Controls.Add(c);

            var run = NewButton("Preparar este equipo", Theme.ButtonKind.Primary);
            run.Click += (s, e) => RunSetup();
            stack.Controls.Add(NewButtonRow(run));

            page.Controls.Add(stack);
            return page;
        }

        private sealed class SetupStep
        {
            public string Name;
            public Func<Task<int>> Run;   // 0 = OK, 3010 = OK con reinicio, otro = fallo, ScriptHost.ExitCancelled = cancelado
        }

        private async void RunSetup()
        {
            var steps = new List<SetupStep>();
            if (_stLocation.Checked) steps.Add(new SetupStep { Name = "Ubicación",            Run = () => RunModule(BuildRunOptions("location", false, false, null)) });
            if (_stMedia.Checked)    steps.Add(new SetupStep { Name = "Micrófono y cámara",   Run = () => RunSupportStep("Enable-MediaConsent | Out-Null") });
            if (_stPower.Checked)    steps.Add(new SetupStep { Name = "Energía",              Run = () => RunSupportStep("Set-NoSleepPower | Out-Null") });
            if (_stTime.Checked)     steps.Add(new SetupStep { Name = "Hora",                 Run = () => RunSupportStep("Sync-SystemTime | Out-Null") });
            if (_stApps.Checked)     steps.Add(new SetupStep { Name = "Aplicaciones",         Run = () => RunModule(BuildRunOptions("apps", false, false, null)) });
            if (_stCheckIn.Checked)  steps.Add(new SetupStep { Name = "Check-in de Zoho",     Run = () => RunModule(BuildRunOptions("location", true, true, null)) });
            if (steps.Count == 0 && !_stReport.Checked)
            {
                Dialogs.Info(this, "Alta de puesto", "Marca al menos un paso.");
                return;
            }

            var what = "Se va a preparar este equipo. Pasos:\n\n  · " +
                       string.Join("\n  · ", steps.ConvertAll(x => x.Name)) + (_stReport.Checked ? "\n  · Informe del equipo (PDF)" : "") +
                       "\n\nLos cambios de registro son reversibles con 'Revertir'; las aplicaciones instaladas no.";
            if (!Dialogs.Confirm(this, "Alta de puesto", what, "Preparar equipo")) return;

            _log.Clear();
            var results = new List<string>();
            bool anyFail = false, cancelled = false, reboot = false;
            int n = 0;
            foreach (var step in steps)
            {
                n++;
                SetBusy(true, "Alta de puesto " + n + "/" + steps.Count + ": " + step.Name + "...");
                Append(LogLevel.Info, "");
                Append(LogLevel.Info, "ALTA DE PUESTO - Paso " + n + " de " + steps.Count + ": " + step.Name);
                var code = await step.Run();
                if (code == ScriptHost.ExitCancelled) { cancelled = true; results.Add("Cancelado: " + step.Name + ""); break; }
                if (code == Program.ExitRebootNeeded) { reboot = true; results.Add("Correcto: " + step.Name + " (requiere reinicio)"); continue; }
                if (code == 0) results.Add("Correcto: " + step.Name);
                else { anyFail = true; results.Add("FALLO: " + step.Name + ": " + DescribeExit(code)); }
            }

            string reportPath = null;
            if (_stReport.Checked && !cancelled)
            {
                SetBusy(true, "Alta de puesto: generando el informe...");
                reportPath = await RunSupportValue(
                    "param($Root, $Tecnico) Export-SupportReport -Root $Root -Tecnico $Tecnico -Notas 'Alta de puesto'",
                    new Dictionary<string, object> { { "Root", _args.Root }, { "Tecnico", Environment.UserName } });
                results.Add(reportPath != null ? "Correcto: Informe: " + reportPath : "FALLO: Informe: no se pudo guardar");
            }

            var summary = string.Join("\n", results);
            if (cancelled)
                SetBusy(false, "Alta de puesto cancelada.", StatusKind.Warn);
            else if (anyFail)
                SetBusy(false, "Alta de puesto terminada con fallos. Mira el resultado.", StatusKind.Error);
            else
                SetBusy(false, reboot ? "Alta de puesto terminada. Requiere reinicio." : "Alta de puesto terminada.", reboot ? StatusKind.Warn : StatusKind.Ok);

            Append(LogLevel.Info, "");
            Append(anyFail ? LogLevel.Warn : LogLevel.Ok, "RESUMEN DEL ALTA DE PUESTO");
            foreach (var r in results) Append(r.StartsWith("FALLO") ? LogLevel.Error : r.StartsWith("Cancelado") ? LogLevel.Warn : LogLevel.Ok, "  " + r);

            if (!cancelled)
            {
                if (anyFail) Dialogs.Warn(this, "Alta de puesto", "Terminado con fallos:\n\n" + summary + "\n\nMira el resultado para el detalle.");
                else Dialogs.Info(this, "Alta de puesto", (reboot ? "Terminado. El equipo requiere reinicio.\n\n" : "Equipo listo.\n\n") + summary);
                if (!string.IsNullOrEmpty(reportPath) && System.IO.File.Exists(reportPath))
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + reportPath + "\""); } catch { }
                }
            }
            if (_appsLoaded) await RefreshApps();
        }

        /// <summary>Acción suelta de Soporte como paso del alta: 0 si no lanzó, ExitCancelled si se paró, 1 si falló.</summary>
        private Task<int> RunSupportStep(string script)
        {
            return Task.Run(() =>
            {
                try { SharedHost().Invoke(script); return 0; }
                catch (PipelineStoppedException) { return ScriptHost.ExitCancelled; }
                catch (Exception ex) { Append(LogLevel.Error, "ERROR: " + ex.Message); return 1; }
            });
        }

        /// <summary>Como RunSupportStep pero devuelve el último valor de salida (ruta del reporte). Null si falló.</summary>
        private Task<string> RunSupportValue(string script, IDictionary<string, object> parameters)
        {
            return Task.Run(() =>
            {
                try
                {
                    var res = SharedHost().Invoke(script, parameters);
                    return (res != null && res.Count > 0 && res[res.Count - 1] != null) ? res[res.Count - 1].BaseObject?.ToString() : null;
                }
                catch (Exception ex) { Append(LogLevel.Error, "ERROR: " + ex.Message); return null; }
            });
        }

        // -------------------------------------------------------------------
        //  Historial: últimas ejecuciones en este equipo (a partir de los logs)
        // -------------------------------------------------------------------
        private async void ShowHistory()
        {
            SetBusy(true, "Leyendo el historial...");
            var rows = new List<PSObject>();
            string error = null;
            await Task.Run(() =>
            {
                try { foreach (var o in SharedHost().Invoke("param($Root) Get-ToolkitHistory -Root $Root -Last 100", new Dictionary<string, object> { { "Root", _args.Root } })) if (o != null) rows.Add(o); }
                catch (Exception ex) { error = ex.Message; }
            });
            SetBusy(false, error == null ? rows.Count + " ejecuciones en el historial." : "No se pudo leer el historial.", error == null ? StatusKind.Info : StatusKind.Error);
            if (error != null) { Dialogs.Warn(this, "Historial", error); return; }
            using (var dlg = new HistoryDialog(rows)) dlg.ShowDialog(this);
        }

        private async void Rollback()
        {
            if (!Dialogs.Confirm(this, "Revertir cambios",
                "Esto revertirá TODOS los cambios de registro aplicados por el toolkit en este equipo.",
                "Revertir", danger: true)) return;

            SetBusy(true, "Revirtiendo...");
            _log.Clear();

            await Task.Run(() =>
            {
                try
                {
                    // Initialize-Toolkit abre un log propio para la reversión y deja el modo en interactivo.
                    SharedHost().Invoke("param($Root) Initialize-Toolkit -Root $Root; Invoke-ToolkitRollback",
                        new Dictionary<string, object> { { "Root", _args.Root } });
                }
                catch (Exception ex) { Append(LogLevel.Error, "ERROR: " + ex.Message); }
            });

            SetBusy(false, "Reversión terminada.");
        }

        private static string DescribeExit(int code)
        {
            switch (code)
            {
                case 0:    return "Terminado correctamente.";
                case 3010: return "Terminado. Requiere reinicio.";
                case 1001: return "Falló el módulo de ubicación.";
                case 1002: return "Falló la instalación de una o más aplicaciones.";
                case 1003: return "Red en estado crítico.";
                case 5:    return "Sin privilegios de administrador.";
                default:   return "Terminado con errores (código " + code + ").";
            }
        }

        private void SetBusy(bool busy, string status, StatusKind kind = StatusKind.Ok)
        {
            // Al deshabilitar el botón pulsado, WinForms pasa el foco al siguiente control
            // activo y la página se desplaza sola. El foco espera en el resultado y vuelve.
            if (busy && !_busy)
            {
                _focusBefore = _split.Panel1.ContainsFocus ? FocusedControl(_split) : null;
                if (_focusBefore != null) _log.Focus();
            }
            _busy = busy;
            foreach (var b in _actionButtons) b.Enabled = !busy;
            _apps.Enabled = !busy;
            _btnUsersRefresh.Enabled = _btnUserNew.Enabled = !busy;
            if (busy)
                _btnUserPwd.Enabled = _btnUserNoPwd.Enabled = _btnUserToggle.Enabled = _btnUserDelete.Enabled = false;
            else
            {
                UpdateUserButtons();
                UpdateFirewallButtons();
            }

            _progress.Visible = busy;
            _btnCancel.Visible = busy;
            _btnCancel.Enabled = busy;
            _elapsed.Visible = busy;
            if (busy)
            {
                _busySince = DateTime.Now;
                _elapsed.Text = "0:00";
                _clock.Start();
                SetStatus(StatusKind.Busy, status);
            }
            else
            {
                _clock.Stop();
                SetStatus(kind, status);
                if (_focusBefore != null && _log.Focused && _focusBefore.CanFocus) _focusBefore.Focus();
                _focusBefore = null;
            }
        }

        private Control _focusBefore;

        private static Control FocusedControl(Control c)
        {
            while (c != null && !c.Focused) c = c.Controls.Cast<Control>().FirstOrDefault(x => x.ContainsFocus);
            return c;
        }

        // -------------------------------------------------------------------
        //  Salida (log de la GUI)
        // -------------------------------------------------------------------

        /// <summary>
        /// Se puede llamar desde cualquier hilo. Encola la línea y programa UN
        /// volcado en el hilo de la UI; las líneas que lleguen mientras tanto
        /// salen en ese mismo volcado.
        /// </summary>
        private void Append(LogLevel level, string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            lock (_pendingLog) _pendingLog.Enqueue(new KeyValuePair<LogLevel, string>(level, text));

            if (!_log.InvokeRequired)
            {
                // Ya en el hilo de la UI (arranque, botones): volcar directamente
                // conserva el orden respecto a lo que hubiera encolado un worker.
                FlushLog();
                return;
            }
            if (System.Threading.Interlocked.Exchange(ref _flushScheduled, 1) == 0)
            {
                try { _log.BeginInvoke(new Action(FlushLog)); }
                catch (InvalidOperationException) { System.Threading.Interlocked.Exchange(ref _flushScheduled, 0); }   // ventana cerrándose
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int WM_SETREDRAW = 0x000B;

        private static readonly System.Text.RegularExpressions.Regex LogPrefix =
            new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \[(\w+)\s*\] ?");

        private void FlushLog()
        {
            // Primero se libera la marca y luego se vacía la cola: una línea que
            // entre en medio programa otro volcado en vez de quedarse colgada.
            System.Threading.Interlocked.Exchange(ref _flushScheduled, 0);
            List<KeyValuePair<LogLevel, string>> batch;
            lock (_pendingLog)
            {
                if (_pendingLog.Count == 0) return;
                batch = new List<KeyValuePair<LogLevel, string>>(_pendingLog);
                _pendingLog.Clear();
            }

            bool many = batch.Count > 1 && _log.IsHandleCreated;
            if (many) SendMessage(_log.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            try
            {
                foreach (var line in batch)
                {
                    // En pantalla sobran la fecha y la etiqueta de nivel: ya lo dice el
                    // color. El archivo de log las conserva.
                    var m = LogPrefix.Match(line.Value);
                    var text = line.Value.Substring(m.Length);
                    if (text.Length > 0 && text.Trim('=').Length == 0) continue;
                    bool step = m.Success && m.Groups[1].Value == "STEP";
                    _log.SelectionStart = _log.TextLength;
                    _log.SelectionLength = 0;
                    _log.SelectionFont = step ? Theme.MonoBold : Theme.Mono;
                    _log.SelectionColor = step ? Theme.Accent : LevelColor(line.Key);
                    _log.AppendText(text + Environment.NewLine);
                }
                _log.SelectionColor = _log.ForeColor;
            }
            finally
            {
                if (many)
                {
                    SendMessage(_log.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
                    _log.Invalidate();
                }
            }
            _log.ScrollToCaret();
        }

        private static Color LevelColor(LogLevel level)
        {
            switch (level)
            {
                case LogLevel.Ok:    return Theme.Ok;
                case LogLevel.Warn:  return Theme.Warn;
                case LogLevel.Error: return Theme.Danger;
                case LogLevel.Debug: return Theme.TextMuted;
                default:             return Theme.Text;
            }
        }
    }

    /// <summary>
    /// Tamaño, posición y separador de la ventana entre sesiones (HKCU). El técnico
    /// que agranda el log no tiene que volver a hacerlo cada vez que abre el toolkit.
    /// </summary>
    internal static class WindowPlacement
    {
        private const string Key = @"Software\Toolkit\Window";
        public static bool HasSavedSplitter { get; private set; }

        public static void Restore(Form f, SplitContainer split)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key))
                {
                    if (k == null) return;
                    int w = (int)k.GetValue("Width", 0), h = (int)k.GetValue("Height", 0);
                    int x = (int)k.GetValue("Left", int.MinValue), y = (int)k.GetValue("Top", int.MinValue);
                    int sd = (int)k.GetValue("Splitter", 0);
                    bool max = (int)k.GetValue("Maximized", 0) == 1;

                    if (w >= f.MinimumSize.Width && h >= f.MinimumSize.Height && x != int.MinValue)
                    {
                        var r = new Rectangle(x, y, w, h);
                        // Solo si sigue cayendo en alguna pantalla (monitor externo desconectado...).
                        if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r)))
                        {
                            f.StartPosition = FormStartPosition.Manual;
                            f.Bounds = r;
                        }
                    }
                    if (max) f.WindowState = FormWindowState.Maximized;
                    if (sd > 0)
                    {
                        HasSavedSplitter = true;
                        f.Load += (s, e) =>
                        {
                            var v = Math.Max(split.Panel1MinSize, Math.Min(sd, split.Height - split.Panel2MinSize - split.SplitterWidth));
                            try { split.SplitterDistance = v; } catch (ArgumentException) { }
                        };
                    }
                }
            }
            catch { }
        }

        public static void Save(Form f, SplitContainer split)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (k == null) return;
                    var b = f.WindowState == FormWindowState.Normal ? f.Bounds : f.RestoreBounds;
                    k.SetValue("Width", b.Width);  k.SetValue("Height", b.Height);
                    k.SetValue("Left", b.Left);    k.SetValue("Top", b.Top);
                    k.SetValue("Maximized", f.WindowState == FormWindowState.Maximized ? 1 : 0);
                    k.SetValue("Splitter", split.SplitterDistance);
                }
            }
            catch { }
        }
    }
}
