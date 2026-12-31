using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Toolkit.App
{
    /// <summary>
    /// Sistema visual único de la aplicación: paleta, fuentes, iconos y fábrica de
    /// controles. Todo lo que se ve pasa por aquí, para que las tres ventanas
    /// (principal, Acerca de, diálogos) se vean como una sola aplicación.
    ///
    /// Los iconos son glifos de "Segoe MDL2 Assets" (viene con Windows 10/11)
    /// pintados a bitmap: no hace falta embeber ningún PNG y escalan con el DPI.
    /// </summary>
    internal static class Theme
    {
        // --- Paleta -----------------------------------------------------------
        // Neutros y un solo color de acento. El rojo, el ambar y el verde se reservan
        // para el ESTADO (resultado, avisos), no para decorar botones.
        public static readonly Color Window     = Color.FromArgb(240, 241, 243);
        public static readonly Color Surface    = Color.White;
        public static readonly Color Border     = Color.FromArgb(200, 204, 209);
        public static readonly Color BorderSoft = Color.FromArgb(228, 230, 233);
        public static readonly Color Text       = Color.FromArgb(32, 36, 42);
        public static readonly Color TextMuted  = Color.FromArgb(92, 99, 108);
        public static readonly Color Accent     = Color.FromArgb(31, 78, 121);
        public static readonly Color AccentDark = Color.FromArgb(23, 60, 94);
        public static readonly Color Ok         = Color.FromArgb(28, 105, 45);
        public static readonly Color Warn       = Color.FromArgb(146, 84, 0);
        public static readonly Color Danger     = Color.FromArgb(168, 34, 26);
        public static readonly Color Hover      = Color.FromArgb(230, 233, 237);

        // --- Fuentes ----------------------------------------------------------
        public static readonly Font Body      = new Font("Segoe UI", 9.5F);
        public static readonly Font BodyBold  = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        public static readonly Font Small     = new Font("Segoe UI", 8.75F);
        public static readonly Font Title     = new Font("Segoe UI Semibold", 11F);
        public static readonly Font Heading   = new Font("Segoe UI Semibold", 13F);
        public static readonly Font Section   = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        public static readonly Font Group     = new Font("Segoe UI", 7.75F, FontStyle.Bold);
        public static readonly Font Mono      = new Font("Consolas", 9.5F);
        public static readonly Font MonoBold  = new Font("Consolas", 9.5F, FontStyle.Bold);

        // --- Glifos Segoe MDL2 Assets ------------------------------------------
        public const string GlyphInfo      = "";   // Info
        public const string GlyphClock     = "";   // Recent
        public const string GlyphError     = "";   // ErrorBadge
        public const string GlyphWarning   = "";   // Warning
        public const string GlyphOk        = "";   // Completed

        private static readonly Dictionary<string, Bitmap> _glyphCache = new Dictionary<string, Bitmap>();

        private static float _dpiScale;

        /// <summary>
        /// Factor de escala del monitor principal (1.0 = 96 ppp, 1.5 = 150 %). Para lo
        /// que el escalado automático de WinForms no toca: bitmaps y columnas de ListView.
        /// </summary>
        public static float DpiScale
        {
            get
            {
                if (_dpiScale <= 0)
                {
                    try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) _dpiScale = g.DpiX / 96F; }
                    catch { _dpiScale = 1F; }
                }
                return _dpiScale;
            }
        }

        /// <summary>Píxeles lógicos (96 ppp) a píxeles de dispositivo.</summary>
        public static int Px(int logical) => (int)Math.Round(logical * DpiScale);

        /// <summary>Glifo pintado a bitmap para usar como Image de un botón o etiqueta. El tamaño es lógico (se escala al DPI).</summary>
        public static Bitmap Glyph(string glyph, Color color, int size = 16)
        {
            size = Px(size);
            var key = glyph + "|" + color.ToArgb() + "|" + size;
            Bitmap bmp;
            if (_glyphCache.TryGetValue(key, out bmp)) return bmp;

            bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            using (var f = new Font("Segoe MDL2 Assets", size * 0.68F, GraphicsUnit.Pixel))
            {
                g.Clear(Color.Transparent);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                TextRenderer.DrawText(g, glyph, f, new Rectangle(0, 0, size, size), color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            _glyphCache[key] = bmp;
            return bmp;
        }

        // --- Botones ----------------------------------------------------------
        public enum ButtonKind { Primary, Secondary, Danger }

        /// <summary>
        /// Un solo aspecto para toda la app, solo texto:
        ///   Primary   acento sólido (la acción principal; una por bloque)
        ///   Secondary blanco con borde (todo lo demás)
        ///   Danger    como Secondary con el texto en rojo (borra o corta algo)
        /// </summary>
        public static Button MakeButton(string text, ButtonKind kind = ButtonKind.Secondary, int? width = null)
        {
            var solid = kind == ButtonKind.Primary;
            var b = new Button
            {
                Text = text,
                AutoSize = width == null,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(width ?? 96, 30),
                Padding = new Padding(width == null ? 10 : 2, 0, width == null ? 10 : 2, 0),
                FlatStyle = FlatStyle.Flat,
                Font = Body,
                Margin = new Padding(0, 0, 8, 8),
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = solid ? Color.White : kind == ButtonKind.Danger ? Danger : Text,
                BackColor = solid ? Accent : Surface
            };
            if (width != null) { b.Width = width.Value; b.Height = 30; }
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = solid ? Accent : Border;
            b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = solid ? AccentDark : Hover;
            // Deshabilitado, un botón sólido con texto gris no se lee: pasa a neutro.
            if (solid) b.EnabledChanged += (s, e) =>
            {
                b.BackColor = b.Enabled ? Accent : Window;
                b.FlatAppearance.BorderColor = b.Enabled ? Accent : Border;
            };
            return b;
        }

        // --- Otros controles ----------------------------------------------------
        public static Label SectionLabel(string text) =>
            new Label
            {
                Text = text, AutoSize = true, Font = Section, ForeColor = Text,
                Margin = new Padding(0, 10, 0, 6)
            };

        /// <summary>Texto explicativo: ocupa el ancho disponible y se parte en líneas.</summary>
        public static Label Hint(string text) =>
            new Label
            {
                Text = text, AutoSize = true,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,   // en un TableLayoutPanel: ajusta y envuelve
                ForeColor = TextMuted, Font = Body,
                Margin = new Padding(0, 0, 0, 10)
            };

        public static CheckBox Check(string text, bool chk) =>
            new CheckBox { Text = text, Checked = chk, AutoSize = true, Font = Body, ForeColor = Text, Margin = new Padding(0, 2, 0, 2) };

        /// <summary>Línea de 1 px, horizontal.</summary>
        public static Panel Rule(DockStyle dock = DockStyle.Top) =>
            new Panel { Dock = dock, Height = 1, BackColor = Border };
    }
}
