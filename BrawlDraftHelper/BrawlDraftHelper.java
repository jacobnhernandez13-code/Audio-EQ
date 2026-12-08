// =====================================================================
//  BRAWL DRAFT HELPER 2.0  -  one file, no libraries. Needs Java 17+.
//
//  Run it as a normal app (no BlueJ needed):
//     Windows:  double-click build.bat once, then double-click BrawlDraftHelper.jar
//     Mac/Linux: ./build.sh  then  java -jar BrawlDraftHelper.jar
//     Or just:  java BrawlDraftHelper.java
//
//  Still works in BlueJ: New Class "BrawlDraftHelper", paste this file,
//  Compile, right-click -> void main(String[] args).
//
//  FAST DRAFTING (the search box always has the keyboard):
//     type a few letters ....... jumps to that brawler (outlined in white)
//     Enter .................... pick it into the box that is picking next
//     Shift+Enter .............. ban it
//     Up / Down ................ choose another match
//     Ctrl+1 .. Ctrl+8 ......... lock suggestion #1..#8 for your team
//     Ctrl+Z ................... undo        Esc ... clear the search
//  Mouse still works: left-click = pick, right-click = ban, right-click a box = clear.
// =====================================================================
import com.sun.net.httpserver.HttpServer;
import java.awt.*;
import java.awt.event.*;
import java.awt.geom.*;
import java.awt.image.BufferedImage;
import java.io.*;
import java.net.*;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.time.Duration;
import java.util.*;
import java.util.List;
import java.util.concurrent.*;
import java.util.concurrent.atomic.*;
import java.util.regex.*;
import javax.imageio.ImageIO;
import javax.swing.*;
import javax.swing.border.*;
import javax.swing.event.*;
import javax.swing.plaf.basic.BasicButtonUI;
import javax.swing.text.JTextComponent;

public class BrawlDraftHelper extends JFrame
{
    static final String APP_VERSION = "2.0";
    static final File HOME = new File(System.getProperty("user.home"), ".brawldrafthelper");

    // ---- theme: dark slate neutrals, one amber accent, muted team colours
    static final Color BG = new Color(0x0F1218);
    static final Color PANEL = new Color(0x151A22);
    static final Color CARD = new Color(0x1B212B);
    static final Color CARD_HI = new Color(0x242B37);
    static final Color LINE = new Color(0x2B3341);
    static final Color FIELD = new Color(0x0B0E13);
    static final Color TEXT = new Color(0xE6E9F0);
    static final Color GOLD = new Color(0xE3B341);      // the accent
    static final Color SOFT = new Color(0x8B95A8);
    static final Color BLUE = new Color(0x4F7FE0);
    static final Color RED = new Color(0xD9545F);
    static final Color PURPLE = new Color(0x8C72E0);
    static final Color GREEN = new Color(0x3DAE85);
    static final Color ORANGE = GOLD;
    static final Color GRAY = new Color(0x2A313D);

    static BrawlDraftHelper APP;

    private final CardLayout cards = new CardLayout();
    private final JPanel root = new JPanel(cards);
    private String card = "";
    final MenuPanel menu;
    final DraftPanel draft;
    final CollectionPanel collection;
    final DataPanel dataPanel;
    final AccountPanel account;

    public static void main(String[] args)
    {
        if (args.length > 0 && args[0].equals("--dump-data")) {
            System.out.print(DEFAULT_DATA);
            return;
        }
        System.setProperty("awt.useSystemAAFontSettings", "on");
        System.setProperty("swing.aatext", "true");
        Settings.load();
        Db.reload();
        Owned.load();
        SwingUtilities.invokeLater(() -> {
            UIManager.put("ToolTip.background", CARD_HI);
            UIManager.put("ToolTip.foreground", Color.WHITE);
            UIManager.put("ToolTip.border", new CompoundBorder(new LineBorder(LINE), new EmptyBorder(4, 8, 4, 8)));
            UIManager.put("ToolTip.font", plain(12));
            APP = new BrawlDraftHelper();
            APP.setVisible(true);
            FaceLoader.start();
            Google.startupSync();
        });
    }

    public BrawlDraftHelper()
    {
        super("Brawl Draft Helper " + APP_VERSION);
        setDefaultCloseOperation(DISPOSE_ON_CLOSE);
        root.setBackground(BG);
        setContentPane(root);
        menu = new MenuPanel();
        draft = new DraftPanel();
        collection = new CollectionPanel();
        dataPanel = new DataPanel();
        account = new AccountPanel();
        root.add(menu, "menu");
        root.add(draft, "draft");
        root.add(collection, "collection");
        root.add(dataPanel, "data");
        root.add(account, "account");
        go("menu");

        // Typing anywhere on the draft screen goes into the search box.
        KeyboardFocusManager.getCurrentKeyboardFocusManager().addKeyEventDispatcher(e -> {
            if (!"draft".equals(card) || !isActive() || e.getID() != KeyEvent.KEY_TYPED) return false;
            Component f = KeyboardFocusManager.getCurrentKeyboardFocusManager().getFocusOwner();
            if (f instanceof JTextComponent) return false;
            char c = e.getKeyChar();
            if (c < ' ' || c == KeyEvent.CHAR_UNDEFINED || e.isControlDown() || e.isAltDown()) return false;
            draft.typeIntoSearch(c);
            return true;
        });

        setSize(1360, 840);
        setMinimumSize(new Dimension(1120, 700));
        setLocationRelativeTo(null);
    }

    void go(String name)
    {
        card = name;
        cards.show(root, name);
        switch (name) {
            case "menu": menu.onShow(); break;
            case "draft": draft.onShow(); break;
            case "collection": collection.onShow(); break;
            case "data": dataPanel.onShow(); break;
            case "account": account.onShow(); break;
            default: break;
        }
    }

    /** New brawlers arrived (online list or new data file). */
    void onBrawlersChanged()
    {
        draft.rebuildTiles();
        collection.rebuildTiles();
        menu.onShow();
    }

    void onSyncStatus()
    {
        account.onShow();
        collection.updateSummary();
        menu.onShow();
    }

    // =================================================================== shared UI helpers

    private static final Font[] FONTS = new Font[64];
    private static final Font[] PLAIN = new Font[64];
    private static String family;

    /** Picks the nicest UI font this computer has (once). */
    private static String family()
    {
        if (family == null) {
            family = "SansSerif";
            try {
                Set<String> have = new HashSet<>(Arrays.asList(
                    GraphicsEnvironment.getLocalGraphicsEnvironment().getAvailableFontFamilyNames()));
                for (String f : new String[] { "Segoe UI", "SF Pro Display", "Helvetica Neue", "Inter", "Roboto",
                                               "Noto Sans", "Ubuntu", "DejaVu Sans" }) {
                    if (have.contains(f)) { family = f; break; }
                }
            } catch (Throwable ignored) { }
        }
        return family;
    }

    static Font font(int size)
    {
        size = Math.max(6, Math.min(63, size));
        Font f = FONTS[size];
        if (f == null) FONTS[size] = f = new Font(family(), Font.BOLD, size);
        return f;
    }

    static Font plain(int size)
    {
        size = Math.max(6, Math.min(63, size));
        Font f = PLAIN[size];
        if (f == null) PLAIN[size] = f = new Font(family(), Font.PLAIN, size);
        return f;
    }

    static Color mix(Color a, Color b, float t)
    {
        return new Color(Math.round(a.getRed() + (b.getRed() - a.getRed()) * t),
                         Math.round(a.getGreen() + (b.getGreen() - a.getGreen()) * t),
                         Math.round(a.getBlue() + (b.getBlue() - a.getBlue()) * t));
    }

    static Color alpha(Color c, int a) { return new Color(c.getRed(), c.getGreen(), c.getBlue(), a); }

    static Graphics2D smooth(Graphics g0)
    {
        Graphics2D g = (Graphics2D) g0.create();
        g.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        g.setRenderingHint(RenderingHints.KEY_TEXT_ANTIALIASING, RenderingHints.VALUE_TEXT_ANTIALIAS_ON);
        g.setRenderingHint(RenderingHints.KEY_STROKE_CONTROL, RenderingHints.VALUE_STROKE_PURE);
        return g;
    }

    private static final Map<String, Integer> FIT = new HashMap<>();

    /** Draws text centred in a width, shrinking the font to fit. Font sizes are cached per text. */
    static void drawCentered(Graphics2D g, String text, int x, int baseline, int width, int maxSize, Color color)
    {
        String k = text + '\u0000' + width + '\u0000' + maxSize;
        Integer fs = FIT.get(k);
        if (fs == null) {
            int s = maxSize;
            while (s > 7 && g.getFontMetrics(font(s)).stringWidth(text) > width - 6) s--;
            FIT.put(k, fs = s);
        }
        g.setFont(font(fs));
        FontMetrics fm = g.getFontMetrics();
        g.setColor(color);
        g.drawString(text, x + (width - fm.stringWidth(text)) / 2, baseline);
    }

    static String ellipsize(FontMetrics fm, String s, int width)
    {
        if (fm.stringWidth(s) <= width) return s;
        int n = s.length();
        while (n > 1 && fm.stringWidth(s.substring(0, n) + "...") > width) n--;
        return s.substring(0, n) + "...";
    }

    static JLabel label(String text, int size, Color color)
    {
        JLabel l = new JLabel(text);
        l.setFont(font(size));
        l.setForeground(color);
        return l;
    }

    static JLabel small(String text)
    {
        JLabel l = new JLabel(text);
        l.setFont(plain(13));
        l.setForeground(SOFT);
        return l;
    }

    static Btn button(String text, Color color, ActionListener action)
    {
        Btn b = new Btn(text, color);
        b.addActionListener(action);
        return b;
    }

    static void recolor(JButton b, Color color) { ((Btn) b).setColor(color); }

    /** Rounded, gradient, game-style button with hover / press feedback and an optional second line. */
    static class Btn extends JButton
    {
        private Color color;
        String sub;
        private boolean on, hover, press;

        Btn(String text, Color c)
        {
            super(text);
            color = c;
            setContentAreaFilled(false);
            setBorderPainted(false);
            setFocusPainted(false);
            setFocusable(false);
            setOpaque(false);
            setForeground(Color.WHITE);
            setFont(font(13));
            setBorder(new EmptyBorder(9, 16, 11, 16));
            setCursor(Cursor.getPredefinedCursor(Cursor.HAND_CURSOR));
            addMouseListener(new MouseAdapter() {
                public void mouseEntered(MouseEvent e) { hover = true; repaint(); }
                public void mouseExited(MouseEvent e) { hover = false; press = false; repaint(); }
                public void mousePressed(MouseEvent e) { press = true; repaint(); }
                public void mouseReleased(MouseEvent e) { press = false; repaint(); }
            });
        }

        void setColor(Color c) { color = c; repaint(); }
        void setOn(boolean o) { if (o != on) { on = o; repaint(); } }

        @Override
        protected void paintComponent(Graphics g0)
        {
            Graphics2D g = smooth(g0);
            int w = getWidth(), h = getHeight();
            float r = 10;
            Color c = isEnabled() ? color : CARD;
            if (press) c = mix(c, Color.BLACK, 0.18f);
            else if (hover && isEnabled()) c = mix(c, Color.WHITE, 0.08f);
            RoundRectangle2D body = new RoundRectangle2D.Float(0.5f, 0.5f, w - 1, h - 2, r, r);
            g.setColor(new Color(0, 0, 0, 70));
            g.fill(new RoundRectangle2D.Float(0.5f, 1.5f, w - 1, h - 2, r, r));
            g.setColor(c);
            g.fill(body);
            g.setColor(new Color(255, 255, 255, on ? 0 : 22));
            g.draw(new Line2D.Float(r / 2, 1, w - r / 2, 1));
            g.setColor(on ? GOLD : new Color(255, 255, 255, 18));
            g.setStroke(new BasicStroke(on ? 2f : 1f));
            g.draw(body);

            boolean light = (c.getRed() * 299 + c.getGreen() * 587 + c.getBlue() * 114) / 1000 > 150;
            Color fg = !isEnabled() ? new Color(255, 255, 255, 90) : light ? new Color(0x1A1406) : TEXT;
            String t = getText();
            g.setFont(getFont());
            FontMetrics fm = g.getFontMetrics();
            int cy = (h - 2) / 2;
            g.setColor(fg);
            if (sub == null) {
                g.drawString(t, (w - fm.stringWidth(t)) / 2, cy + (fm.getAscent() - fm.getDescent()) / 2);
            } else {
                g.drawString(t, (w - fm.stringWidth(t)) / 2, cy - 2);
                g.setFont(plain(12));
                FontMetrics f2 = g.getFontMetrics();
                g.setColor(light ? new Color(0x3A2E10) : SOFT);
                g.drawString(sub, (w - f2.stringWidth(sub)) / 2, cy + f2.getAscent());
            }
            g.dispose();
        }
    }

    /** Dark rounded dropdown with a chevron. */
    static <T> JComboBox<T> combo(T[] items)
    {
        JComboBox<T> c = new JComboBox<>(items) {
            @Override
            protected void paintComponent(Graphics g0)
            {
                Graphics2D g = smooth(g0);
                g.setColor(CARD);
                g.fill(new RoundRectangle2D.Float(0, 0, getWidth(), getHeight(), 12, 12));
                g.setColor(LINE);
                g.draw(new RoundRectangle2D.Float(0.5f, 0.5f, getWidth() - 1, getHeight() - 1, 12, 12));
                g.dispose();
                super.paintComponent(g0);
            }
        };
        c.setUI(new javax.swing.plaf.basic.BasicComboBoxUI() {
            @Override
            protected JButton createArrowButton()
            {
                JButton b = new JButton() {
                    @Override
                    protected void paintComponent(Graphics g0)
                    {
                        Graphics2D g = smooth(g0);
                        int cx = getWidth() / 2 - 2, cy = getHeight() / 2;
                        g.setColor(SOFT);
                        g.setStroke(new BasicStroke(2f, BasicStroke.CAP_ROUND, BasicStroke.JOIN_ROUND));
                        g.drawPolyline(new int[] { cx - 4, cx, cx + 4 }, new int[] { cy - 2, cy + 2, cy - 2 }, 3);
                        g.dispose();
                    }
                };
                b.setContentAreaFilled(false);
                b.setBorderPainted(false);
                b.setFocusable(false);
                b.setOpaque(false);
                b.setPreferredSize(new Dimension(26, 26));
                return b;
            }

            @Override
            public void paintCurrentValueBackground(Graphics g, Rectangle bounds, boolean hasFocus) { }
        });
        c.setOpaque(false);
        c.setFocusable(false);
        c.setMaximumRowCount(24);
        c.setBackground(CARD);
        c.setForeground(Color.WHITE);
        c.setFont(font(13));
        c.setBorder(new EmptyBorder(4, 8, 4, 2));
        c.setRenderer(new DefaultListCellRenderer() {
            @Override
            public Component getListCellRendererComponent(JList<?> list, Object value, int index, boolean sel, boolean focus)
            {
                super.getListCellRendererComponent(list, value, index, sel, focus);
                setFont(font(13));
                setForeground(Color.WHITE);
                if (index < 0) {
                    setOpaque(false);
                    setBorder(new EmptyBorder(0, 0, 0, 0));
                } else {
                    setOpaque(true);
                    setBackground(sel ? BLUE : CARD);
                    setBorder(new EmptyBorder(6, 10, 6, 10));
                }
                return this;
            }
        });
        return c;
    }

    static JPanel row(int gap, Component... cs)
    {
        JPanel p = new JPanel(new FlowLayout(FlowLayout.LEFT, gap, 4));
        p.setOpaque(false);
        for (Component c : cs) p.add(c);
        return p;
    }

    /** Scroll pane with a slim rounded scrollbar and no ugly borders. */
    static JScrollPane scroller(Component view, Color bg)
    {
        JScrollPane sp = new JScrollPane(view);
        sp.setBorder(null);
        sp.setOpaque(false);
        sp.getViewport().setBackground(bg);
        sp.setHorizontalScrollBarPolicy(ScrollPaneConstants.HORIZONTAL_SCROLLBAR_NEVER);
        JScrollBar sb = sp.getVerticalScrollBar();
        sb.setUnitIncrement(30);
        sb.setPreferredSize(new Dimension(10, 0));
        sb.setOpaque(false);
        sb.setUI(new javax.swing.plaf.basic.BasicScrollBarUI() {
            @Override
            protected JButton createDecreaseButton(int o) { return zero(); }
            @Override
            protected JButton createIncreaseButton(int o) { return zero(); }
            private JButton zero()
            {
                JButton b = new JButton();
                b.setPreferredSize(new Dimension(0, 0));
                return b;
            }
            @Override
            protected void paintTrack(Graphics g, JComponent c, Rectangle r) { g.setColor(bg); g.fillRect(r.x, r.y, r.width, r.height); }
            @Override
            protected void paintThumb(Graphics g0, JComponent c, Rectangle r)
            {
                Graphics2D g = smooth(g0);
                g.setColor(isThumbRollover() ? SOFT : LINE);
                g.fill(new RoundRectangle2D.Float(r.x + 2, r.y + 2, r.width - 4, r.height - 4, 6, 6));
                g.dispose();
            }
        });
        return sp;
    }

    /** Rounded dark background + accent outline when focused, shared by the text boxes. */
    static void paintFieldBg(Graphics g0, JComponent c, boolean accent)
    {
        Graphics2D g = smooth(g0);
        int w = c.getWidth(), h = c.getHeight();
        g.setColor(FIELD);
        g.fill(new RoundRectangle2D.Float(0, 0, w, h, 12, 12));
        g.setColor(c.hasFocus() || accent ? GOLD : LINE);
        g.setStroke(new BasicStroke(c.hasFocus() || accent ? 2f : 1f));
        g.draw(new RoundRectangle2D.Float(1, 1, w - 2, h - 2, 12, 12));
        g.dispose();
    }

    static class Field extends JTextField
    {
        final String placeholder;
        boolean accent;

        Field(int cols, String placeholder)
        {
            super(cols);
            this.placeholder = placeholder;
            setOpaque(false);
            setForeground(Color.WHITE);
            setCaretColor(Color.WHITE);
            setSelectionColor(BLUE);
            setSelectedTextColor(Color.WHITE);
            setFont(plain(14));
            setBorder(new EmptyBorder(7, 12, 7, 12));
            addFocusListener(new FocusAdapter() {
                public void focusGained(FocusEvent e) { repaint(); }
                public void focusLost(FocusEvent e) { repaint(); }
            });
        }

        @Override
        protected void paintComponent(Graphics g0)
        {
            paintFieldBg(g0, this, accent);
            super.paintComponent(g0);
            if (getText().isEmpty() && placeholder != null) {
                Graphics2D g = smooth(g0);
                g.setFont(plain(getFont().getSize() > 15 ? 15 : 13));
                g.setColor(new Color(0x6E76B0));
                Insets in = getInsets();
                FontMetrics fm = g.getFontMetrics();
                g.drawString(placeholder, in.left + 2, (getHeight() + fm.getAscent() - fm.getDescent()) / 2);
                g.dispose();
            }
        }
    }

    static class PassField extends JPasswordField
    {
        PassField(int cols)
        {
            super(cols);
            setOpaque(false);
            setForeground(Color.WHITE);
            setCaretColor(Color.WHITE);
            setFont(plain(14));
            setBorder(new EmptyBorder(7, 12, 7, 12));
        }

        @Override
        protected void paintComponent(Graphics g0) { paintFieldBg(g0, this, false); super.paintComponent(g0); }
    }

    /** Rounded card used to group things on the pages. */
    static class Card extends JPanel
    {
        Card(LayoutManager lm)
        {
            super(lm);
            setOpaque(false);
            setBorder(new EmptyBorder(16, 20, 16, 20));
        }

        @Override
        protected void paintComponent(Graphics g0)
        {
            Graphics2D g = smooth(g0);
            g.setColor(CARD);
            g.fill(new RoundRectangle2D.Float(0, 0, getWidth(), getHeight(), 14, 14));
            g.setColor(LINE);
            g.draw(new RoundRectangle2D.Float(0.5f, 0.5f, getWidth() - 1, getHeight() - 1, 14, 14));
            g.dispose();
        }
    }

    /** Small pill: a coloured dot + text, or (for 1-2 characters) a solid coloured number badge. */
    static class Chip extends JLabel
    {
        Color dot;

        Chip(String text, Color dot)
        {
            super(text);
            this.dot = new Color(dot.getRed(), dot.getGreen(), dot.getBlue());
            setFont(font(12));
            setForeground(TEXT);
            boolean badge = text.length() > 0 && text.length() <= 2;
            setBorder(badge ? new EmptyBorder(4, 9, 4, 9) : new EmptyBorder(5, 24, 5, 12));
            if (badge) setForeground(Color.WHITE);
        }

        @Override
        protected void paintComponent(Graphics g0)
        {
            if (getText() == null || getText().isEmpty()) return;
            Graphics2D g = smooth(g0);
            int w = getWidth(), h = getHeight();
            boolean badge = getText().length() <= 2;
            RoundRectangle2D pill = new RoundRectangle2D.Float(0.5f, 0.5f, w - 1, h - 1, h, h);
            if (badge) {
                g.setColor(dot);
                g.fill(pill);
            } else {
                g.setColor(CARD_HI);
                g.fill(pill);
                g.setColor(LINE);
                g.draw(pill);
                g.setColor(dot);
                g.fillOval(10, h / 2 - 4, 8, 8);
            }
            g.dispose();
            super.paintComponent(g0);
        }
    }

    /** Back button + title + subtitle across the top of a page. */
    JPanel pageHeader(String title, String subtitle)
    {
        JPanel h = new JPanel(new BorderLayout(16, 0));
        h.setOpaque(false);
        h.setBorder(new EmptyBorder(14, 18, 6, 18));
        Btn back = button("‹  Menu", CARD_HI, e -> go("menu"));
        JPanel wrap = new JPanel(new GridBagLayout());
        wrap.setOpaque(false);
        wrap.add(back);
        h.add(wrap, BorderLayout.WEST);
        JPanel t = new JPanel(new GridLayout(2, 1));
        t.setOpaque(false);
        t.add(label(title, 24, TEXT));
        t.add(small(subtitle));
        h.add(t, BorderLayout.CENTER);
        return h;
    }

    /** Panel that always fits the scroll pane's width (so grids shrink instead of being cut off). */
    static class WidthHolder extends JPanel implements Scrollable
    {
        WidthHolder(Component c, Color bg)
        {
            super(new BorderLayout());
            setBackground(bg);
            add(c, BorderLayout.NORTH);
        }

        public Dimension getPreferredScrollableViewportSize() { return getPreferredSize(); }
        public int getScrollableUnitIncrement(Rectangle r, int o, int d) { return 30; }
        public int getScrollableBlockIncrement(Rectangle r, int o, int d) { return r.height - 40; }
        public boolean getScrollableTracksViewportWidth() { return true; }
        public boolean getScrollableTracksViewportHeight() { return false; }
    }

    /** Fills a vertical panel with one titled section per class (or one "results" section while searching). */
    static void fillSections(JPanel holder, List<Brawler> list, boolean grouped, Map<Brawler, ? extends JComponent> tiles, int cols)
    {
        holder.removeAll();
        if (!grouped) {
            addSection(holder, list.isEmpty() ? "NO MATCHES" : "RESULTS", GOLD, list, tiles, cols);
        } else {
            for (Brawler.Role r : Brawler.Role.ORDER) {
                List<Brawler> l = new ArrayList<>();
                for (Brawler b : list) if (b.getRole() == r) l.add(b);
                if (!l.isEmpty()) addSection(holder, r.label.toUpperCase(Locale.ROOT), r.color, l, tiles, cols);
            }
        }
        holder.revalidate();
        holder.repaint();
    }

    private static void addSection(JPanel holder, String title, Color c, List<Brawler> l, Map<Brawler, ? extends JComponent> tiles, int cols)
    {
        String count = String.valueOf(l.size());
        JComponent head = new JComponent() {
            @Override
            protected void paintComponent(Graphics g0)
            {
                Graphics2D g = smooth(g0);
                g.setColor(c);
                g.fillRoundRect(2, 9, 4, 14, 4, 4);
                g.setFont(font(12));
                FontMetrics fm = g.getFontMetrics();
                g.setColor(TEXT);
                g.drawString(title, 14, 21);
                g.setFont(plain(12));
                g.setColor(SOFT);
                g.drawString(count, 22 + fm.stringWidth(title), 21);
                g.setColor(LINE);
                g.fillRect(36 + fm.stringWidth(title) + g.getFontMetrics().stringWidth(count), 16, getWidth(), 1);
                g.dispose();
            }
        };
        head.setPreferredSize(new Dimension(100, 30));
        head.setMaximumSize(new Dimension(Integer.MAX_VALUE, 30));
        head.setAlignmentX(Component.LEFT_ALIGNMENT);
        holder.add(head);
        JPanel gp = new JPanel(new GridLayout(0, cols, 6, 6));
        gp.setOpaque(false);
        for (Brawler b : l) { JComponent t = tiles.get(b); if (t != null) gp.add(t); }
        gp.setAlignmentX(Component.LEFT_ALIGNMENT);
        gp.setMaximumSize(new Dimension(Integer.MAX_VALUE, gp.getPreferredSize().height));
        holder.add(gp);
        holder.add(Box.createVerticalStrut(10));
    }

    static String read(File f) throws IOException
    {
        return new String(Files.readAllBytes(f.toPath()), StandardCharsets.UTF_8);
    }

    static void write(File f, String text) throws IOException
    {
        f.getParentFile().mkdirs();
        File tmp = new File(f.getPath() + ".tmp");
        Files.write(tmp.toPath(), text.getBytes(StandardCharsets.UTF_8));
        Files.move(tmp.toPath(), f.toPath(), StandardCopyOption.REPLACE_EXISTING);
    }

    static final HttpClient HTTP = HttpClient.newBuilder()
        .connectTimeout(Duration.ofSeconds(8))
        .followRedirects(HttpClient.Redirect.NORMAL)
        .proxy(ProxySelector.getDefault())
        .build();

    static byte[] download(String url) throws IOException
    {
        try {
            HttpRequest req = HttpRequest.newBuilder(URI.create(url)).timeout(Duration.ofSeconds(15))
                .header("User-Agent", "BrawlDraftHelper/" + APP_VERSION).GET().build();
            HttpResponse<byte[]> r = HTTP.send(req, HttpResponse.BodyHandlers.ofByteArray());
            if (r.statusCode() != 200) throw new IOException("HTTP " + r.statusCode() + " from " + url);
            return r.body();
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new IOException("interrupted");
        } catch (IllegalArgumentException e) {
            throw new IOException("bad address: " + url);
        }
    }

    static ThreadFactory daemon(String name)
    {
        AtomicInteger n = new AtomicInteger();
        return r -> {
            Thread t = new Thread(r, name + "-" + n.incrementAndGet());
            t.setDaemon(true);
            return t;
        };
    }

    /** Big gradient background used by the full-screen pages. */
    static class PagePanel extends JPanel
    {
        PagePanel(LayoutManager lm) { super(lm); setOpaque(true); }

        @Override
        protected void paintComponent(Graphics g0)
        {
            Graphics2D g = (Graphics2D) g0.create();
            int w = getWidth(), h = getHeight();
            g.setColor(BG);
            g.fillRect(0, 0, w, h);
            float rad = Math.max(w, h) * 0.6f;
            if (rad > 0) {
                g.setPaint(new RadialGradientPaint(new Point2D.Float(w / 2f, -h * 0.15f), rad, new float[] { 0f, 1f },
                    new Color[] { new Color(80, 100, 150, 40), new Color(80, 100, 150, 0) }));
                g.fillRect(0, 0, w, h);
            }
            g.dispose();
        }
    }

    // =================================================================== MENU

    final class MenuPanel extends PagePanel
    {
        private final Chip dataChip = new Chip("", alpha(BLUE, 150));
        private final Chip brawlChip = new Chip("", alpha(PURPLE, 150));
        private final Chip acctChip = new Chip("", alpha(GREEN, 150));

        MenuPanel()
        {
            super(new GridBagLayout());
            JPanel col = new JPanel();
            col.setOpaque(false);
            col.setLayout(new BoxLayout(col, BoxLayout.Y_AXIS));

            JComponent title = new JComponent() {
                @Override
                protected void paintComponent(Graphics g0)
                {
                    Graphics2D g = smooth(g0);
                    String a = "Brawl Draft Helper";
                    g.setFont(font(44));
                    FontMetrics fm = g.getFontMetrics();
                    g.setColor(TEXT);
                    g.drawString(a, (getWidth() - fm.stringWidth(a)) / 2, 52);
                    g.setColor(GOLD);
                    g.fillRoundRect(getWidth() / 2 - 28, 70, 56, 3, 3, 3);
                    g.setFont(font(12));
                    fm = g.getFontMetrics();
                    String b = "R A N K E D   D R A F T   A S S I S T A N T";
                    g.setColor(SOFT);
                    g.drawString(b, (getWidth() - fm.stringWidth(b)) / 2, 96);
                    g.dispose();
                }
            };
            Dimension td = new Dimension(560, 104);
            title.setPreferredSize(td);
            title.setMaximumSize(td);
            title.setAlignmentX(CENTER_ALIGNMENT);
            col.add(title);
            JLabel sub = small("v" + APP_VERSION);
            sub.setAlignmentX(CENTER_ALIGNMENT);
            col.add(sub);
            col.add(Box.createVerticalStrut(28));

            col.add(big("START DRAFT", "Type picks as they happen, get the best counter-picks", ORANGE, 72, () -> go("draft")));
            col.add(Box.createVerticalStrut(12));
            col.add(big("MY BRAWLERS", "Owned, Power 11, your 6 free season brawlers, buffies", CARD_HI, 60, () -> go("collection")));
            col.add(Box.createVerticalStrut(12));
            col.add(big("UPDATE DATA", "Ranked maps, tier list, counters", CARD_HI, 60, () -> go("data")));
            col.add(Box.createVerticalStrut(12));
            col.add(big("GOOGLE ACCOUNT", "Keep your brawler list in your Google Drive", CARD_HI, 60, () -> go("account")));
            col.add(Box.createVerticalStrut(12));
            Btn quit = big("Quit", null, CARD, 42, () -> dispose());
            col.add(quit);
            col.add(Box.createVerticalStrut(26));

            JPanel chips = new JPanel(new FlowLayout(FlowLayout.CENTER, 8, 0));
            chips.setOpaque(false);
            chips.add(dataChip);
            chips.add(brawlChip);
            chips.add(acctChip);
            chips.setAlignmentX(CENTER_ALIGNMENT);
            col.add(chips);
            col.add(Box.createVerticalStrut(12));
            JLabel tip = small("Press Enter to start drafting");
            tip.setAlignmentX(CENTER_ALIGNMENT);
            col.add(tip);
            add(col);

            getInputMap(WHEN_IN_FOCUSED_WINDOW).put(KeyStroke.getKeyStroke("ENTER"), "start");
            getActionMap().put("start", new AbstractAction() {
                public void actionPerformed(ActionEvent e) { if ("menu".equals(card)) go("draft"); }
            });
        }

        private Btn big(String text, String subText, Color c, int height, Runnable r)
        {
            Btn b = button(text, c, e -> r.run());
            b.sub = subText;
            b.setFont(font(subText == null ? 14 : 17));
            Dimension d = new Dimension(460, height);
            b.setPreferredSize(d);
            b.setMaximumSize(d);
            b.setAlignmentX(CENTER_ALIGNMENT);
            return b;
        }

        void onShow()
        {
            Db d = Db.cur;
            dataChip.setText("Data: " + d.version.replaceAll("\\s*\\(.*\\)", ""));
            brawlChip.setText(d.list.size() + " brawlers  ·  " + Owned.summary());
            acctChip.setText(Google.signedIn() ? "Google: " + Settings.get("google.email", "signed in") : "Saved on this computer");
            dataChip.setToolTipText(d.version + "  (" + d.source + ")");
        }
    }

    // =================================================================== DRAFT

    final class DraftPanel extends JPanel
    {
        final SlotPanel[] ally = new SlotPanel[3], enemy = new SlotPanel[3];
        final List<SlotPanel> slots = new ArrayList<>(6);
        SlotPanel selected;
        final Set<Brawler> banned = new LinkedHashSet<>();
        final Map<Brawler, BrawlerTile> tiles = new HashMap<>();
        final List<BrawlerTile> rankedTiles = new ArrayList<>();
        final Deque<Object[]> undo = new ArrayDeque<>();

        JComboBox<String> modeBox;
        JComboBox<Db.MapInfo> mapBox;
        JComboBox<Recommender.Pool> poolBox;
        JLabel mapInfo, header, status, bansLabel;   // mapInfo/header/bansLabel are Chips
        JTextField search;
        JPanel grid;
        final SuggestionRow[] rows = new SuggestionRow[8];
        Btn usFirst, themFirst;
        final Btn[] meBtn = new Btn[3];
        boolean weFirst = true, updating;
        int meIdx;
        Db.MapInfo currentMap;
        List<Brawler> matches = new ArrayList<>();
        int matchIdx;
        Brawler enterTarget;
        List<Recommender.Suggestion> lastList = Collections.emptyList();

        DraftPanel()
        {
            super(new BorderLayout());
            setBackground(BG);
            add(buildLeft(), BorderLayout.WEST);
            add(buildCenter(), BorderLayout.CENTER);
            add(buildRight(), BorderLayout.EAST);
            status = new JLabel("Type a name:  Enter = pick   \u00b7   Shift+Enter = ban   \u00b7   \u2191\u2193 = other match   \u00b7   Ctrl+1-8 = lock suggestion   \u00b7   Ctrl+Z = undo   \u00b7   Esc = clear");
            status.setOpaque(true);
            status.setBackground(PANEL);
            status.setForeground(SOFT);
            status.setFont(plain(13));
            status.setBorder(new CompoundBorder(new MatteBorder(1, 0, 0, 0, LINE), new EmptyBorder(7, 14, 7, 14)));
            add(status, BorderLayout.SOUTH);

            weFirst = !"false".equals(Settings.get("weFirst", "true"));
            meIdx = Math.max(0, Math.min(2, parseInt(Settings.get("myPick", "0"), 0)));
            setPickOrder(weFirst);
            setMe(meIdx);
            String mode = Settings.get("mode", Db.cur.modes.keySet().iterator().next());
            setMode(Db.cur.modes.containsKey(mode) ? mode : Db.cur.modes.keySet().iterator().next(),
                    Settings.get("map", null));
            rebuildTiles();
        }

        void onShow()
        {
            refresh();
            SwingUtilities.invokeLater(() -> search.requestFocusInWindow());
        }

        // ------------------------------------------------------------ layout

        private JPanel buildLeft()
        {
            JPanel left = new JPanel();
            left.setLayout(new BoxLayout(left, BoxLayout.Y_AXIS));
            left.setBackground(PANEL);
            left.setBorder(new CompoundBorder(new MatteBorder(0, 0, 0, 1, LINE), new EmptyBorder(10, 12, 10, 12)));

            left.add(sectionTitle("YOUR TEAM", BLUE));
            left.add(Box.createVerticalStrut(2));
            for (int i = 0; i < 3; i++) {
                ally[i] = new SlotPanel(true, i + 1, this::slotClicked);
                slots.add(ally[i]);
                left.add(Box.createVerticalStrut(5));
                left.add(ally[i]);
            }
            left.add(Box.createVerticalStrut(6));
            JComponent vs = new JComponent() {
                @Override
                protected void paintComponent(Graphics g0)
                {
                    Graphics2D g = smooth(g0);
                    int w = getWidth(), h = getHeight(), cx = w / 2, cy = h / 2;
                    g.setColor(LINE);
                    g.fillRect(8, cy, cx - 26, 1);
                    g.fillRect(cx + 18, cy, w - cx - 26, 1);
                    g.setColor(CARD_HI);
                    g.fillOval(cx - 16, cy - 16, 32, 32);
                    g.setColor(LINE);
                    g.drawOval(cx - 16, cy - 16, 32, 32);
                    drawCentered(g, "VS", cx - 16, cy + 5, 32, 12, SOFT);
                    g.dispose();
                }
            };
            Dimension vd = new Dimension(290, 40);
            vs.setPreferredSize(vd);
            vs.setMaximumSize(vd);
            vs.setAlignmentX(CENTER_ALIGNMENT);
            left.add(vs);
            left.add(sectionTitle("ENEMY TEAM", RED));
            for (int i = 0; i < 3; i++) {
                enemy[i] = new SlotPanel(false, i + 4, this::slotClicked);
                slots.add(enemy[i]);
                left.add(Box.createVerticalStrut(5));
                left.add(enemy[i]);
            }
            bansLabel = new Chip("", alpha(RED, 110));
            bansLabel.setAlignmentX(CENTER_ALIGNMENT);
            left.add(Box.createVerticalStrut(10));
            left.add(bansLabel);
            left.add(Box.createVerticalGlue());

            JPanel ctl = new JPanel(new GridLayout(0, 1, 0, 6));
            ctl.setOpaque(false);
            ctl.setMaximumSize(new Dimension(290, 190));
            ctl.setAlignmentX(CENTER_ALIGNMENT);

            usFirst = button("We pick 1st", BLUE, e -> { pushUndo(); setPickOrder(true); refresh(); });
            themFirst = button("They pick 1st", RED, e -> { pushUndo(); setPickOrder(false); refresh(); });
            JPanel fp = new JPanel(new GridLayout(1, 2, 6, 0));
            fp.setOpaque(false);
            fp.add(usFirst);
            fp.add(themFirst);
            ctl.add(fp);

            JPanel mp = new JPanel(new GridLayout(1, 4, 6, 0));
            mp.setOpaque(false);
            JLabel iam = label("MY PICK", 11, SOFT);
            iam.setHorizontalAlignment(SwingConstants.CENTER);
            mp.add(iam);
            for (int i = 0; i < 3; i++) {
                final int idx = i;
                meBtn[i] = button("#", PURPLE, e -> { setMe(idx); refresh(); });
                mp.add(meBtn[i]);
            }
            ctl.add(mp);

            JPanel bp = new JPanel(new GridLayout(1, 3, 6, 0));
            bp.setOpaque(false);
            bp.add(button("Undo", CARD_HI, e -> undo()));
            bp.add(button("New match", CARD_HI, e -> newMatch()));
            bp.add(button("Menu", CARD_HI, e -> go("menu")));
            ctl.add(bp);
            left.add(Box.createVerticalStrut(10));
            left.add(ctl);
            return left;
        }

        private JComponent sectionTitle(String text, Color c)
        {
            JComponent t = new JComponent() {
                @Override
                protected void paintComponent(Graphics g0)
                {
                    Graphics2D g = smooth(g0);
                    g.setColor(c);
                    g.fillRoundRect(4, 6, 4, 12, 4, 4);
                    g.setFont(font(11));
                    g.setColor(SOFT);
                    g.drawString(text, 14, 17);
                    g.dispose();
                }
            };
            Dimension d = new Dimension(290, 22);
            t.setPreferredSize(d);
            t.setMaximumSize(d);
            t.setAlignmentX(CENTER_ALIGNMENT);
            return t;
        }

        private JPanel buildCenter()
        {
            JPanel center = new JPanel(new BorderLayout());
            center.setBackground(BG);

            JPanel top = new JPanel(new FlowLayout(FlowLayout.LEFT, 8, 8));
            top.setBackground(PANEL);
            top.setBorder(new CompoundBorder(new MatteBorder(0, 0, 1, 0, LINE), new EmptyBorder(2, 8, 2, 8)));
            top.add(label("MODE", 12, SOFT));
            modeBox = combo(Db.cur.modes.keySet().toArray(new String[0]));
            modeBox.addActionListener(e -> {
                if (!updating) { setMode((String) modeBox.getSelectedItem(), null); refresh(); }
            });
            top.add(modeBox);
            top.add(Box.createHorizontalStrut(6));
            top.add(label("MAP", 12, SOFT));
            mapBox = combo(new Db.MapInfo[0]);
            mapBox.setPrototypeDisplayValue(new Db.MapInfo("", "* Healthy Middle Ground", null, false));
            mapBox.addActionListener(e -> {
                if (!updating) { chooseMap((Db.MapInfo) mapBox.getSelectedItem()); refresh(); }
            });
            top.add(mapBox);
            mapInfo = new Chip("", alpha(BLUE, 120));
            top.add(mapInfo);
            poolBox = combo(Recommender.Pool.values());
            poolBox.setSelectedItem(Recommender.Pool.parse(Settings.get("pool", Owned.anyMaxed() ? "READY" : "ALL")));
            poolBox.setToolTipText("Which brawlers to suggest for YOUR pick (set them up in My Brawlers)");
            poolBox.addActionListener(e -> {
                Settings.set("pool", ((Recommender.Pool) poolBox.getSelectedItem()).name());
                refresh();
            });
            center.add(top, BorderLayout.NORTH);

            JPanel body = new JPanel(new BorderLayout());
            body.setBackground(BG);
            JPanel sr = new JPanel(new BorderLayout(10, 0));
            sr.setBackground(BG);
            sr.setBorder(new EmptyBorder(12, 12, 4, 12));
            Field f = new Field(0, "Type a brawler...   Enter = pick   ·   Shift+Enter = ban");
            f.accent = true;
            f.setFont(font(18));
            f.setBorder(new EmptyBorder(9, 14, 9, 14));
            search = f;
            search.getDocument().addDocumentListener(new DocumentListener() {
                public void insertUpdate(DocumentEvent e) { rebuildGrid(); }
                public void removeUpdate(DocumentEvent e) { rebuildGrid(); }
                public void changedUpdate(DocumentEvent e) { rebuildGrid(); }
            });
            bindKeys();
            sr.add(search, BorderLayout.CENTER);
            JPanel pool = new JPanel(new FlowLayout(FlowLayout.RIGHT, 6, 6));
            pool.setOpaque(false);
            pool.add(label("SUGGEST", 12, SOFT));
            pool.add(poolBox);
            sr.add(pool, BorderLayout.EAST);
            body.add(sr, BorderLayout.NORTH);

            grid = new JPanel();
            grid.setLayout(new BoxLayout(grid, BoxLayout.Y_AXIS));
            grid.setBackground(BG);
            grid.setBorder(new EmptyBorder(4, 14, 12, 14));
            body.add(scroller(new WidthHolder(grid, BG), BG), BorderLayout.CENTER);
            center.add(body, BorderLayout.CENTER);
            return center;
        }

        private JPanel buildRight()
        {
            JPanel right = new JPanel(new BorderLayout(0, 8));
            right.setBackground(PANEL);
            right.setPreferredSize(new Dimension(350, 0));
            right.setBorder(new CompoundBorder(new MatteBorder(0, 1, 0, 0, LINE), new EmptyBorder(12, 10, 10, 10)));
            JPanel head = new JPanel(new BorderLayout(0, 4));
            head.setOpaque(false);
            head.add(label("Best picks", 20, TEXT), BorderLayout.NORTH);
            header = new Chip("", alpha(PURPLE, 140));
            JPanel hw = new JPanel(new FlowLayout(FlowLayout.LEFT, 0, 0));
            hw.setOpaque(false);
            hw.add(header);
            head.add(hw, BorderLayout.CENTER);
            right.add(head, BorderLayout.NORTH);

            JPanel list = new JPanel(new GridLayout(rows.length, 1, 0, 6));
            list.setOpaque(false);
            for (int i = 0; i < rows.length; i++) {
                rows[i] = new SuggestionRow(i + 1, b -> pickForMyTeam(b));
                list.add(rows[i]);
            }
            right.add(list, BorderLayout.CENTER);
            return right;
        }

        private void bindKeys()
        {
            InputMap im = search.getInputMap(JComponent.WHEN_FOCUSED);
            ActionMap am = search.getActionMap();
            bind(im, am, "ENTER", () -> { if (enterTarget != null) assign(enterTarget, target()); });
            bind(im, am, "shift ENTER", () -> { if (enterTarget != null) toggleBan(enterTarget); });
            bind(im, am, "ctrl B", () -> { if (enterTarget != null) toggleBan(enterTarget); });
            bind(im, am, "ESCAPE", () -> {
                if (!search.getText().isEmpty()) search.setText("");
                else { selected = null; refresh(); }
            });
            bind(im, am, "DOWN", () -> moveMatch(1));
            bind(im, am, "UP", () -> moveMatch(-1));
            bind(im, am, "ctrl Z", this::undo);
            for (int i = 1; i <= 8; i++) {
                final int n = i;
                bind(im, am, "ctrl " + i, () -> { if (n <= lastList.size()) pickForMyTeam(lastList.get(n - 1).brawler); });
            }
        }

        private void bind(InputMap im, ActionMap am, String key, Runnable r)
        {
            im.put(KeyStroke.getKeyStroke(key), key);
            am.put(key, new AbstractAction() { public void actionPerformed(ActionEvent e) { r.run(); } });
        }

        void typeIntoSearch(char c)
        {
            search.requestFocusInWindow();
            search.setCaretPosition(search.getText().length());
            search.replaceSelection(String.valueOf(c));
        }

        // ------------------------------------------------------------ tiles & search

        void rebuildTiles()
        {
            for (Brawler b : Db.cur.list) {
                if (!tiles.containsKey(b)) tiles.put(b, new BrawlerTile(b, this::tileClicked));
            }
            rankedTiles.clear();
            rebuildGrid();
            refresh();
        }

        private void rebuildGrid()
        {
            String q = Brawler.key(search.getText());
            matches = Db.cur.search(q);
            fillSections(grid, matches, q.isEmpty(), tiles, 8);
            matchIdx = 0;
            pickEnterTarget(q.isEmpty() ? null : firstFree(0, 1));
        }

        private Brawler firstFree(int from, int dir)
        {
            int n = matches.size();
            for (int k = 0; k < n; k++) {
                int i = Math.floorMod(from + k * dir, n);
                Brawler b = matches.get(i);
                if (!banned.contains(b) && holderOf(b) == null) { matchIdx = i; return b; }
            }
            return null;
        }

        private void moveMatch(int dir)
        {
            if (matches.isEmpty() || search.getText().isEmpty()) return;
            pickEnterTarget(firstFree(matchIdx + dir, dir));
        }

        private void pickEnterTarget(Brawler b)
        {
            if (enterTarget != null && tiles.get(enterTarget) != null) tiles.get(enterTarget).setTarget(false);
            enterTarget = b;
            if (b != null) {
                BrawlerTile t = tiles.get(b);
                t.setTarget(true);
                t.scrollRectToVisible(new Rectangle(0, 0, t.getWidth(), t.getHeight()));
                SlotPanel tg = target();
                say("Enter = " + b.getName() + (tg == null ? "" : " for " + (tg.isFriendly() ? "your team" : "enemy")
                    + " pick #" + tg.getOrder()) + "   |   Shift+Enter = ban " + b.getName());
            }
        }

        // ------------------------------------------------------------ events

        void slotClicked(SlotPanel s, MouseEvent e, boolean onBadge)
        {
            if (SwingUtilities.isRightMouseButton(e) || e.isControlDown()) {
                pushUndo();
                s.setBrawler(null);
                say("Cleared that box.");
            } else if (onBadge) {
                pushUndo();
                cycleOrder(s);
            } else if (e.getClickCount() >= 2 && s.isFriendly()) {
                for (int i = 0; i < 3; i++) if (ally[i] == s) setMe(i);
                selected = null;
            } else {
                selected = (selected == s) ? null : s;
                if (selected != null) say("Box selected - the next brawler you pick goes here.");
            }
            refresh();
            search.requestFocusInWindow();
        }

        void tileClicked(Brawler b, boolean rightClick)
        {
            if (rightClick) toggleBan(b);
            else assign(b, target());
            search.requestFocusInWindow();
        }

        private SlotPanel target() { return selected != null ? selected : nextPickSlot(); }

        private void toggleBan(Brawler b)
        {
            if (holderOf(b) != null) {
                say(b.getName() + " is already picked, it can't be banned.");
                return;
            }
            pushUndo();
            if (banned.remove(b)) {
                say(b.getName() + " unbanned.");
            } else {
                banned.add(b);
                say(b.getName() + " banned.");
            }
            clearSearchAndRefresh();
        }

        private void assign(Brawler b, SlotPanel target)
        {
            if (target == null) { say("All 6 picks are done. Right-click a box to clear it, or New match."); return; }
            if (banned.contains(b)) { say(b.getName() + " is banned (right-click it to unban)."); return; }
            SlotPanel holder = holderOf(b);
            if (holder != null && holder != target) { say(b.getName() + " is already picked."); return; }
            pushUndo();
            target.setBrawler(b);
            selected = null;
            say((target.isFriendly() ? "Your team" : "Enemy") + " pick #" + target.getOrder() + ": " + b.getName());
            clearSearchAndRefresh();
        }

        private void clearSearchAndRefresh()
        {
            if (!search.getText().isEmpty()) search.setText("");      // triggers rebuildGrid
            refresh();
        }

        private void pickForMyTeam(Brawler b)
        {
            SlotPanel me = ally[meIdx];
            SlotPanel target = me.getBrawler() == null ? me : null;
            if (target == null) {
                for (SlotPanel s : ally) {
                    if (s.getBrawler() == null && (target == null || s.getOrder() < target.getOrder())) target = s;
                }
            }
            assign(b, target);
        }

        private void pushUndo()
        {
            Brawler[] picks = new Brawler[6];
            int[] orders = new int[6];
            for (int i = 0; i < 6; i++) { picks[i] = slots.get(i).getBrawler(); orders[i] = slots.get(i).getOrder(); }
            undo.push(new Object[] { picks, new ArrayList<>(banned), orders, weFirst });
            if (undo.size() > 60) undo.removeLast();
        }

        @SuppressWarnings("unchecked")
        private void undo()
        {
            Object[] s = undo.poll();
            if (s == null) { say("Nothing to undo."); return; }
            Brawler[] picks = (Brawler[]) s[0];
            int[] orders = (int[]) s[2];
            for (int i = 0; i < 6; i++) { slots.get(i).setBrawler(picks[i]); slots.get(i).setOrder(orders[i]); }
            banned.clear();
            banned.addAll((List<Brawler>) s[1]);
            weFirst = (Boolean) s[3];
            updateToggles();
            selected = null;
            say("Undone.");
            rebuildGrid();
            refresh();
        }

        void newMatch()
        {
            for (SlotPanel s : slots) s.setBrawler(null);
            banned.clear();
            undo.clear();
            selected = null;
            search.setText("");
            say("New match. Set MODE / MAP / first pick at the top-left, then type picks as they happen.");
            refresh();
            search.requestFocusInWindow();
        }

        /** Standard ranked order 1-2-2-1: first team gets picks 1,4,5 and the other 2,3,6. */
        private void setPickOrder(boolean first)
        {
            weFirst = first;
            Settings.set("weFirst", String.valueOf(first));
            int[] a = { 1, 4, 5 }, b = { 2, 3, 6 };
            for (int i = 0; i < 3; i++) {
                ally[i].setOrder(first ? a[i] : b[i]);
                enemy[i].setOrder(first ? b[i] : a[i]);
            }
            updateToggles();
        }

        private void setMe(int idx)
        {
            meIdx = idx;
            Settings.set("myPick", String.valueOf(idx));
            for (int i = 0; i < 3; i++) ally[i].setMe(i == idx);
            updateToggles();
            say("You are pick #" + ally[idx].getOrder() + ". Suggestions are for you.");
        }

        private void updateToggles()
        {
            usFirst.setColor(weFirst ? mix(BLUE, CARD, 0.35f) : CARD_HI);
            themFirst.setColor(weFirst ? CARD_HI : mix(RED, CARD, 0.35f));
            for (int i = 0; i < 3; i++) {
                meBtn[i].setText("#" + ally[i].getOrder());
                meBtn[i].setColor(i == meIdx ? mix(PURPLE, CARD, 0.3f) : CARD_HI);
            }
        }

        private void cycleOrder(SlotPanel s)
        {
            int next = s.getOrder() % 6 + 1;
            for (SlotPanel o : slots) if (o != s && o.getOrder() == next) o.setOrder(s.getOrder());
            s.setOrder(next);
            updateToggles();
            say("Pick order changed: that box now picks #" + next + ".");
        }

        // ------------------------------------------------------------ mode / map

        private void setMode(String mode, String preferMap)
        {
            updating = true;
            modeBox.setSelectedItem(mode);
            Settings.set("mode", mode);
            mapBox.removeAllItems();
            Db.ModeInfo mi = Db.cur.modes.get(mode);
            Db.MapInfo pick = null;
            for (Db.MapInfo m : mi.maps) {
                mapBox.addItem(m);
                if (pick == null && !m.other) pick = m;
                if (preferMap != null && m.name.equalsIgnoreCase(preferMap)) pick = m;
            }
            currentMap = pick;
            mapBox.setSelectedItem(pick);
            if (pick != null) Settings.set("map", pick.name);
            updating = false;
        }

        private void chooseMap(Db.MapInfo m)
        {
            if (m == null) return;
            if (m.other) {
                String name = JOptionPane.showInputDialog(BrawlDraftHelper.this, "Type the map name:", "Other map",
                                                          JOptionPane.QUESTION_MESSAGE);
                if (name == null || name.trim().isEmpty()) {
                    updating = true;
                    mapBox.setSelectedItem(currentMap);
                    updating = false;
                    return;
                }
                EnumSet<Db.Trait> t = askMapTraits(name.trim());
                String mode = (String) modeBox.getSelectedItem();
                m = Db.cur.addCustomMap(mode, name.trim(), t);
                setMode(mode, m.name);
            } else if (m.traits == null) {
                m.traits = askMapTraits(m.name);
                Db.saveCustomTraits(m);
            }
            currentMap = m;
            Settings.set("map", m.name);
        }

        private EnumSet<Db.Trait> askMapTraits(String map)
        {
            JCheckBox open = new JCheckBox(Db.Trait.OPEN.label);
            JCheckBox walls = new JCheckBox(Db.Trait.WALLS.label);
            JCheckBox bushes = new JCheckBox(Db.Trait.BUSHES.label);
            JOptionPane.showConfirmDialog(BrawlDraftHelper.this,
                new Object[] { "What is " + map + " like?  Tick all that fit (none = balanced).", open, walls, bushes },
                "Map type", JOptionPane.DEFAULT_OPTION, JOptionPane.QUESTION_MESSAGE);
            EnumSet<Db.Trait> t = EnumSet.noneOf(Db.Trait.class);
            if (open.isSelected()) t.add(Db.Trait.OPEN);
            if (walls.isSelected()) t.add(Db.Trait.WALLS);
            if (bushes.isSelected()) t.add(Db.Trait.BUSHES);
            return t;
        }

        // ------------------------------------------------------------ state

        private SlotPanel nextPickSlot()
        {
            SlotPanel best = null;
            for (SlotPanel s : slots) {
                if (s.getBrawler() == null && (best == null || s.getOrder() < best.getOrder())) best = s;
            }
            return best;
        }

        private SlotPanel holderOf(Brawler b)
        {
            for (SlotPanel s : slots) if (s.getBrawler() == b) return s;
            return null;
        }

        void refresh()
        {
            Db db = Db.cur;
            SlotPanel next = nextPickSlot();
            for (SlotPanel s : slots) {
                s.setPicking(s == next);
                s.setSelected(s == selected);
            }

            List<Brawler> allies = new ArrayList<>(3), enemies = new ArrayList<>(3);
            for (SlotPanel s : ally) if (s.getBrawler() != null) allies.add(s.getBrawler());
            for (SlotPanel s : enemy) if (s.getBrawler() != null) enemies.add(s.getBrawler());
            boolean[] unavailable = new boolean[db.list.size()];
            for (Brawler b : banned) if (b.id < unavailable.length) unavailable[b.id] = true;
            for (Brawler b : allies) unavailable[b.id] = true;
            for (Brawler b : enemies) unavailable[b.id] = true;

            for (Map.Entry<Brawler, BrawlerTile> en : tiles.entrySet()) {
                Brawler b = en.getKey();
                en.getValue().setState(banned.contains(b) ? BrawlerTile.BANNED
                    : allies.contains(b) ? BrawlerTile.ALLY
                    : enemies.contains(b) ? BrawlerTile.ENEMY : BrawlerTile.FREE);
            }

            SlotPanel me = ally[meIdx];
            boolean forMe = me.getBrawler() == null;
            int enemyLeft = 0;
            for (SlotPanel s : enemy) {
                if (s.getBrawler() == null && (!forMe || s.getOrder() > me.getOrder())) enemyLeft++;
            }

            mapInfo.setText(currentMap == null ? "pick a map" : (currentMap.ranked ? "Ranked  \u00b7  " : "")
                + Db.describe(currentMap.traits));
            Recommender.Pool pool = (Recommender.Pool) poolBox.getSelectedItem();
            lastList = Recommender.suggest(db, (String) modeBox.getSelectedItem(), currentMap, allies, enemies,
                                           unavailable, enemyLeft, forMe, pool, rows.length);

            if (!forMe) header.setText("You locked " + me.getBrawler().getName() + " - ideas for teammates");
            else header.setText((me == next ? "YOUR TURN - pick #" : "For YOU - you pick #") + me.getOrder()
                + (pool == Recommender.Pool.ALL ? "" : "  (" + pool.shortLabel + ")"));

            for (BrawlerTile t : rankedTiles) t.setRank(0);
            rankedTiles.clear();
            for (int i = 0; i < rows.length; i++) {
                Recommender.Suggestion s = i < lastList.size() ? lastList.get(i) : null;
                rows[i].setSuggestion(s);
                if (s != null && i < 3) {
                    BrawlerTile t = tiles.get(s.brawler);
                    if (t != null) { t.setRank(i + 1); rankedTiles.add(t); }
                }
            }

            StringBuilder bans = new StringBuilder();
            for (Brawler b : banned) bans.append(bans.length() == 0 ? "BANS: " : ", ").append(b.getName());
            bansLabel.setText(bans.length() == 0 ? "No bans yet  \u00b7  Shift+Enter or right-click" : bans.toString());

            if (enterTarget != null && (banned.contains(enterTarget) || holderOf(enterTarget) != null)) {
                pickEnterTarget(firstFree(matchIdx, 1));
            }
        }

        private void say(String msg) { status.setText(" " + msg); }
    }

    // =================================================================== MY BRAWLERS

    final class CollectionPanel extends JPanel
    {
        private final Map<Brawler, CollTile> tiles = new HashMap<>();
        private final JPanel grid = new JPanel();
        private final Field search = new Field(16, "Search brawlers...");
        private final Chip summary = new Chip("", alpha(PURPLE, 150));
        private final Chip sync = new Chip("", alpha(GREEN, 130));

        CollectionPanel()
        {
            super(new BorderLayout());
            setBackground(BG);
            JPanel top = new PagePanel(new BorderLayout());
            top.setBorder(new MatteBorder(0, 0, 1, 0, LINE));
            top.add(pageHeader("My Brawlers", "Click: Not owned \u2192 Owned \u2192 Power 11 \u2192 Free season pick (you get 6)   "
                + "\u00b7   Right-click: Buffies 0-3   \u00b7   Ranked needs Power 11"), BorderLayout.NORTH);
            JPanel bar = new JPanel(new BorderLayout());
            bar.setOpaque(false);
            bar.setBorder(new EmptyBorder(0, 14, 10, 18));
            bar.add(row(8, search, summary, sync), BorderLayout.WEST);
            bar.add(row(8, button("All owned", CARD_HI, e -> bulk(1)), button("All Power 11", CARD_HI, e -> bulk(2)),
                           button("Clear all", CARD, e -> bulk(0))), BorderLayout.EAST);
            top.add(bar, BorderLayout.SOUTH);
            add(top, BorderLayout.NORTH);

            search.getDocument().addDocumentListener(new DocumentListener() {
                public void insertUpdate(DocumentEvent e) { rebuildGrid(); }
                public void removeUpdate(DocumentEvent e) { rebuildGrid(); }
                public void changedUpdate(DocumentEvent e) { rebuildGrid(); }
            });
            grid.setLayout(new BoxLayout(grid, BoxLayout.Y_AXIS));
            grid.setBackground(BG);
            grid.setBorder(new EmptyBorder(6, 18, 14, 18));
            add(scroller(new WidthHolder(grid, BG), BG), BorderLayout.CENTER);
            rebuildTiles();
        }

        void onShow()
        {
            updateSummary();
            grid.repaint();
        }

        void rebuildTiles()
        {
            for (Brawler b : Db.cur.list) if (!tiles.containsKey(b)) tiles.put(b, new CollTile(b));
            rebuildGrid();
        }

        private void rebuildGrid()
        {
            String q = Brawler.key(search.getText());
            fillSections(grid, Db.cur.search(q), q.isEmpty(), tiles, 11);
        }

        private void bulk(int own)
        {
            String what = own == 0 ? "mark every brawler as NOT owned" : own == 1 ? "mark every brawler as owned"
                : "mark every brawler as maxed";
            if (JOptionPane.showConfirmDialog(BrawlDraftHelper.this, "Really " + what + "?", "My Brawlers",
                    JOptionPane.YES_NO_OPTION) != JOptionPane.YES_OPTION) return;
            for (Brawler b : Db.cur.list) Owned.put(b, own, own == 0 ? 0 : Owned.buffies(b));
            Owned.changed();
            grid.repaint();
            updateSummary();
        }

        void updateSummary()
        {
            summary.setText(Owned.summary());
            sync.setText(Google.signedIn() ? "Google: " + Google.status() : "Saved on this computer");
        }

        final class CollTile extends JComponent
        {
            private final Brawler b;

            CollTile(Brawler b)
            {
                this.b = b;
                setPreferredSize(new Dimension(78, 98));
                setCursor(Cursor.getPredefinedCursor(Cursor.HAND_CURSOR));
                setToolTipText(b.getName() + " - " + b.getRarity().label + " " + b.getRole().label);
                addMouseListener(new MouseAdapter() {
                    public void mousePressed(MouseEvent e)
                    {
                        int own = Owned.own(b), buf = Owned.buffies(b);
                        if (SwingUtilities.isRightMouseButton(e) || e.isControlDown()) {
                            buf = (buf + 1) % 4;
                            if (own == 0) own = 1;
                        } else {
                            own = (own + 1) % 4;
                        }
                        Owned.put(b, own, buf);
                        Owned.changed();
                        repaint();
                        updateSummary();
                    }
                });
            }

            @Override
            protected void paintComponent(Graphics g0)
            {
                Graphics2D g = smooth(g0);
                int w = getWidth();
                int size = Math.min(w - 6, getHeight() - 22);
                int x = (w - size) / 2, y = 3;
                float arc = Math.max(8, size / 6f);
                RoundRectangle2D box = new RoundRectangle2D.Float(x, y, size, size, arc, arc);
                int own = Owned.own(b);
                boolean free = Db.cur.isFree(b);
                BrawlerTile.paintPortrait(g, b, x, y, size);
                if (own == 0 && !free) {
                    g.setColor(new Color(8, 10, 14, 185));
                    g.fill(box);
                }
                String tag = free || own == 3 ? "SEASON" : own == 2 ? "P11" : own == 1 ? "OWNED" : null;
                Color tc = free || own == 3 ? PURPLE : own == 2 ? GOLD : GREEN;
                if (own >= 2 || free) {
                    g.setColor(tc);
                    g.setStroke(new BasicStroke(2f));
                    g.draw(new RoundRectangle2D.Float(x + 1, y + 1, size - 2, size - 2, arc, arc));
                }
                if (tag != null) {
                    g.setFont(font(9));
                    int tw = g.getFontMetrics().stringWidth(tag) + 10;
                    g.setColor(tc);
                    g.fill(new RoundRectangle2D.Float(x + size - tw - 3, y + 3, tw, 14, 14, 14));
                    drawCentered(g, tag, x + size - tw - 3, y + 13, tw, 9, own == 2 && !free ? new Color(0x1A1406) : Color.WHITE);
                }
                int buf = Owned.buffies(b);
                for (int i = 0; i < 3; i++) {
                    int bx = x + 5 + i * 10, by = y + 6;
                    g.setColor(i < buf ? new Color(0x5FD0E8) : new Color(0, 0, 0, 120));
                    g.fillOval(bx, by, 7, 7);
                }
                g.setFont(font(11));
                FontMetrics fm = g.getFontMetrics();
                String n = ellipsize(fm, b.getName(), w - 4);
                g.setColor(own == 0 && !free ? SOFT : TEXT);
                g.drawString(n, (w - fm.stringWidth(n)) / 2, y + size + 15);
                g.dispose();
            }
        }
    }

    // =================================================================== UPDATE DATA

    final class DataPanel extends PagePanel
    {
        private final JTextArea info = new JTextArea(14, 70);
        private final Field url = new Field(40, "https://...  (a 'raw' link to a draftdata.txt)");

        DataPanel()
        {
            super(new BorderLayout());
            add(pageHeader("Update Data", "Ranked map pool, tier list, counters and free brawlers all live in one text file"),
                BorderLayout.NORTH);
            JPanel col = new JPanel();
            col.setOpaque(false);
            col.setLayout(new BoxLayout(col, BoxLayout.Y_AXIS));
            col.setBorder(new EmptyBorder(6, 18, 18, 18));

            Card dl = new Card(new BorderLayout(0, 8));
            dl.add(label("Download an update", 15, TEXT), BorderLayout.NORTH);
            url.setText(Settings.get("dataUrl", ""));
            JPanel dlRow = new JPanel(new BorderLayout(10, 0));
            dlRow.setOpaque(false);
            dlRow.add(url, BorderLayout.CENTER);
            dlRow.add(button("Download & use", GOLD, e -> downloadData()), BorderLayout.EAST);
            dl.add(dlRow, BorderLayout.CENTER);
            dl.add(small("Host the file anywhere (e.g. a GitHub Gist) and everyone with the app can update in one click each season."),
                   BorderLayout.SOUTH);
            col.add(left(dl));
            col.add(Box.createVerticalStrut(12));

            Card own = new Card(new BorderLayout(0, 8));
            own.add(label("Edit it yourself", 15, TEXT), BorderLayout.NORTH);
            own.add(row(8,
                button("Open my data file", CARD_HI, e -> openDataFile()),
                button("Reload", CARD_HI, e -> reloadData("Reloaded.")),
                button("Load a file...", CARD_HI, e -> loadDataFrom()),
                button("Reset to built-in", CARD, e -> resetData()),
                button("Refresh brawlers & pictures", CARD_HI, e -> {
                    FaceLoader.refreshOnline();
                    info.append("\nChecking Brawlify for new brawlers and pictures...");
                })), BorderLayout.CENTER);
            col.add(left(own));
            col.add(Box.createVerticalStrut(12));

            Card st = new Card(new BorderLayout(0, 8));
            st.add(label("Status", 15, TEXT), BorderLayout.NORTH);
            info.setEditable(false);
            info.setLineWrap(true);
            info.setWrapStyleWord(true);
            info.setFont(new Font(Font.MONOSPACED, Font.PLAIN, 13));
            info.setBackground(FIELD);
            info.setForeground(new Color(0xDDE1FF));
            info.setBorder(new EmptyBorder(10, 12, 10, 12));
            st.add(scroller(info, FIELD), BorderLayout.CENTER);
            col.add(left(st));
            add(col, BorderLayout.CENTER);
        }

        private Component left(JComponent c)
        {
            c.setAlignmentX(LEFT_ALIGNMENT);
            if (!(c.getComponentCount() > 0 && c.getComponent(c.getComponentCount() - 1) instanceof JScrollPane))
                c.setMaximumSize(new Dimension(Integer.MAX_VALUE, c.getPreferredSize().height));
            return c;
        }

        void onShow()
        {
            Db d = Db.cur;
            StringBuilder sb = new StringBuilder();
            sb.append("Data version : ").append(d.version).append("\n");
            sb.append("Loaded from  : ").append(d.source).append("\n");
            sb.append("Your file    : ").append(Db.userFile().getPath())
              .append(Db.userFile().exists() ? "" : "  (not created yet - click 'Open my data file')").append("\n");
            sb.append("Brawlers     : ").append(d.list.size()).append("   (online list: ")
              .append(FaceLoader.onlineStatus).append(")\n");
            int ranked = 0, maps = 0;
            for (Db.ModeInfo m : d.modes.values()) for (Db.MapInfo mi : m.maps) if (!mi.other) { maps++; if (mi.ranked) ranked++; }
            sb.append("Maps         : ").append(maps).append(" (").append(ranked).append(" marked ranked)\n");
            sb.append("Tier list    : ").append(d.tier.size()).append(" brawlers rated\n");
            sb.append("Free/season  : ").append(d.freeNames.isEmpty() ? "none" : String.join(", ", d.freeNames)).append("\n");
            if (!d.warnings.isEmpty()) {
                sb.append("\nWarnings (names the data mentions that aren't known yet):\n");
                for (String w : d.warnings) sb.append("  - ").append(w).append("\n");
            }
            info.setText(sb.toString());
            info.setCaretPosition(0);
        }

        private void downloadData()
        {
            String u = url.getText().trim();
            if (u.isEmpty()) { info.append("\nPaste the web address of a data file first (e.g. a raw GitHub/Gist link)."); return; }
            Settings.set("dataUrl", u);
            info.append("\nDownloading " + u + " ...");
            new Thread(() -> {
                String msg;
                try {
                    String text = new String(download(u), StandardCharsets.UTF_8);
                    String err = Db.validate(text);
                    if (err != null) msg = "That file isn't a draft data file: " + err;
                    else { write(Db.userFile(), text); msg = null; }
                } catch (IOException ex) {
                    msg = "Download failed: " + ex.getMessage();
                }
                final String m = msg;
                SwingUtilities.invokeLater(() -> {
                    if (m != null) info.append("\n" + m);
                    else reloadData("Downloaded and loaded the new data.");
                });
            }, "data-download").start();
        }

        private void openDataFile()
        {
            File f = Db.userFile();
            try {
                if (!f.exists()) write(f, DEFAULT_DATA);
                if (Desktop.isDesktopSupported() && Desktop.getDesktop().isSupported(Desktop.Action.OPEN)) {
                    Desktop.getDesktop().open(f);
                    info.append("\nOpened " + f + "\nSave it, then click 'Reload data file'.");
                } else {
                    info.append("\nOpen this file in any text editor: " + f);
                }
            } catch (IOException ex) {
                info.append("\nCould not open it: " + ex.getMessage() + "\nThe file is at " + f);
            }
        }

        private void loadDataFrom()
        {
            JFileChooser fc = new JFileChooser();
            if (fc.showOpenDialog(BrawlDraftHelper.this) != JFileChooser.APPROVE_OPTION) return;
            try {
                String text = read(fc.getSelectedFile());
                String err = Db.validate(text);
                if (err != null) { info.append("\nNot a draft data file: " + err); return; }
                write(Db.userFile(), text);
                reloadData("Loaded " + fc.getSelectedFile().getName());
            } catch (IOException ex) {
                info.append("\nCould not read it: " + ex.getMessage());
            }
        }

        private void resetData()
        {
            if (JOptionPane.showConfirmDialog(BrawlDraftHelper.this, "Delete your data file and go back to the built-in data?",
                    "Reset data", JOptionPane.YES_NO_OPTION) != JOptionPane.YES_OPTION) return;
            Db.userFile().delete();
            reloadData("Back to built-in data.");
        }

        private void reloadData(String msg)
        {
            Db.reload();
            draft.updating = true;
            draft.modeBox.removeAllItems();
            for (String m : Db.cur.modes.keySet()) draft.modeBox.addItem(m);
            draft.updating = false;
            String mode = Db.cur.modes.containsKey(Settings.get("mode", "")) ? Settings.get("mode", "")
                : Db.cur.modes.keySet().iterator().next();
            draft.setMode(mode, Settings.get("map", null));
            onBrawlersChanged();
            FaceLoader.loadMissingFaces();
            onShow();
            info.append("\n" + msg);
        }
    }

    // =================================================================== GOOGLE ACCOUNT

    final class AccountPanel extends PagePanel
    {
        private final JLabel state = label("", 17, Color.WHITE);
        private final Field id = new Field(44, "xxxxxxxx.apps.googleusercontent.com");
        private final PassField secret = new PassField(30);
        private final JButton signIn, sync, signOut;

        AccountPanel()
        {
            super(new BorderLayout());
            add(pageHeader("Google Account", "Keep your brawler list in your Google Drive so it follows you to any computer"),
                BorderLayout.NORTH);
            JPanel col = new JPanel();
            col.setOpaque(false);
            col.setLayout(new BoxLayout(col, BoxLayout.Y_AXIS));
            col.setBorder(new EmptyBorder(6, 18, 18, 18));

            Card acct = new Card(new BorderLayout(0, 10));
            acct.add(state, BorderLayout.NORTH);
            acct.add(small("Always saved on this computer too. The app only uses its own hidden app folder in your Drive."),
                     BorderLayout.CENTER);
            signIn = button("Sign in with Google", GOLD, e -> doSignIn());
            sync = button("Sync now", CARD_HI, e -> {
                Google.syncNow();
                state.setText("Syncing...");
            });
            signOut = button("Sign out", CARD, e -> { Google.signOut(); onShow(); });
            acct.add(row(8, signIn, sync, signOut), BorderLayout.SOUTH);
            col.add(l(acct));
            col.add(Box.createVerticalStrut(12));

            Card setup = new Card(null);
            setup.setLayout(new BoxLayout(setup, BoxLayout.Y_AXIS));
            setup.add(l(label("One-time setup  \u00b7  about 5 minutes, free", 15, TEXT)));
            setup.add(Box.createVerticalStrut(8));
            String[][] steps = {
                { "1", "Open console.cloud.google.com and create a project (any name)." },
                { "2", "APIs & Services \u2192 Library \u2192 search \"Google Drive API\" \u2192 Enable." },
                { "3", "OAuth consent screen \u2192 External \u2192 add your own Gmail as a Test user." },
                { "4", "Credentials \u2192 Create credentials \u2192 OAuth client ID \u2192 type \"Desktop app\"." },
                { "5", "Paste the Client ID and secret below, then click Sign in with Google." },
            };
            for (String[] st : steps) {
                Chip n = new Chip(st[0], CARD_HI);
                JLabel t = new JLabel(st[1]);
                t.setFont(plain(14));
                t.setForeground(Color.WHITE);
                setup.add(l(row(10, n, t)));
            }
            setup.add(Box.createVerticalStrut(10));
            id.setText(Settings.get("google.clientId", ""));
            secret.setText(Settings.get("google.clientSecret", ""));
            JPanel form = new JPanel(new GridBagLayout());
            form.setOpaque(false);
            GridBagConstraints c = new GridBagConstraints();
            c.insets = new Insets(4, 0, 4, 10);
            c.anchor = GridBagConstraints.WEST;
            form.add(label("Client ID", 13, SOFT), c);
            c.gridx = 1; c.fill = GridBagConstraints.HORIZONTAL; c.weightx = 1;
            form.add(id, c);
            c.gridx = 0; c.gridy = 1; c.fill = GridBagConstraints.NONE; c.weightx = 0;
            form.add(label("Client secret", 13, SOFT), c);
            c.gridx = 1; c.fill = GridBagConstraints.HORIZONTAL; c.weightx = 1;
            form.add(secret, c);
            setup.add(l(form));
            col.add(l(setup));
            col.add(Box.createVerticalGlue());
            add(col, BorderLayout.CENTER);
        }

        private JComponent l(JComponent c)
        {
            c.setAlignmentX(LEFT_ALIGNMENT);
            c.setMaximumSize(new Dimension(Integer.MAX_VALUE, c.getPreferredSize().height));
            return c;
        }

        void onShow()
        {
            boolean in = Google.signedIn();
            state.setText(in ? "Signed in: " + Google.status() : "Not signed in.  " + (Google.lastError == null ? "" : Google.lastError));
            sync.setEnabled(in);
            signOut.setEnabled(in);
        }

        private void doSignIn()
        {
            Settings.set("google.clientId", id.getText().trim());
            Settings.set("google.clientSecret", new String(secret.getPassword()).trim());
            if (id.getText().trim().isEmpty()) {
                state.setText("Do the one-time setup below first and paste your Client ID.");
                return;
            }
            state.setText("Your browser is opening - choose your Google account there...");
            signIn.setEnabled(false);
            new Thread(() -> {
                String err = null;
                try {
                    Google.signIn();
                } catch (Exception ex) {
                    err = ex.getMessage() == null ? ex.toString() : ex.getMessage();
                }
                final String e2 = err;
                SwingUtilities.invokeLater(() -> {
                    signIn.setEnabled(true);
                    if (e2 != null) { Google.lastError = "Sign-in failed: " + e2; onShow(); }
                    else { Google.lastError = null; onShow(); Google.syncNow(); }
                });
            }, "google-signin").start();
        }
    }

    static int parseInt(String s, int d)
    {
        try { return Integer.parseInt(s.trim()); } catch (Exception e) { return d; }
    }

    // ===================================================================
    //  Components
    // ===================================================================

    /** One pick box on the left. Click = select, purple number = change order, double-click = YOU, right-click = clear. */
    static class SlotPanel extends JPanel
    {
        interface SlotListener { void slotClicked(SlotPanel slot, MouseEvent e, boolean onBadge); }

        private final boolean friendly;
        private int order;
        private Brawler brawler;
        private boolean me, selected, picking;
        private final Rectangle badge = new Rectangle();

        SlotPanel(boolean friendly, int order, SlotListener listener)
        {
            this.friendly = friendly;
            this.order = order;
            setOpaque(false);
            Dimension d = new Dimension(290, 76);
            setPreferredSize(d);
            setMaximumSize(d);
            setMinimumSize(d);
            setAlignmentX(CENTER_ALIGNMENT);
            setCursor(Cursor.getPredefinedCursor(Cursor.HAND_CURSOR));
            addMouseListener(new MouseAdapter() {
                public void mousePressed(MouseEvent e) { listener.slotClicked(SlotPanel.this, e, badge.contains(e.getPoint())); }
            });
        }

        boolean isFriendly() { return friendly; }
        int getOrder() { return order; }
        void setOrder(int o) { if (o != order) { order = o; repaint(); } }
        Brawler getBrawler() { return brawler; }
        void setBrawler(Brawler b) { if (b != brawler) { brawler = b; repaint(); } }
        void setMe(boolean m) { if (m != me) { me = m; repaint(); } }
        void setSelected(boolean s) { if (s != selected) { selected = s; repaint(); } }
        void setPicking(boolean p) { if (p != picking) { picking = p; repaint(); } }

        @Override
        protected void paintComponent(Graphics g0)
        {
            Graphics2D g = smooth(g0);
            int w = getWidth(), h = getHeight();
            Color team = !friendly ? RED : BLUE;
            boolean filled = brawler != null;
            RoundRectangle2D card = new RoundRectangle2D.Float(0.5f, 0.5f, w - 1, h - 5, 12, 12);

            g.setColor(filled ? CARD_HI : CARD);
            g.fill(card);
            if (filled) {
                g.setPaint(new GradientPaint(0, 0, alpha(team, 55), w * 0.7f, 0, alpha(team, 0)));
                g.fill(card);
            }
            Shape clip = g.getClip();
            g.clip(card);
            g.setColor(me ? PURPLE : team);
            g.fillRect(0, 0, 4, h);
            g.setClip(clip);
            g.setColor(picking ? GOLD : selected ? Color.WHITE : LINE);
            g.setStroke(new BasicStroke(picking || selected ? 2f : 1f, BasicStroke.CAP_ROUND, BasicStroke.JOIN_ROUND, 1f,
                                        selected && !picking ? new float[] { 6f, 5f } : null, 0f));
            g.draw(card);

            int ps = h - 19, px = 14, py = 7;
            if (filled) {
                BrawlerTile.paintPortrait(g, brawler, px, py, ps);
            } else {
                g.setColor(FIELD);
                g.fill(new RoundRectangle2D.Float(px, py, ps, ps, 10, 10));
                g.setColor(LINE);
                g.setStroke(new BasicStroke(1f, BasicStroke.CAP_ROUND, BasicStroke.JOIN_ROUND, 1f, new float[] { 3f, 3f }, 0f));
                g.draw(new RoundRectangle2D.Float(px + 0.5f, py + 0.5f, ps - 1, ps - 1, 10, 10));
                drawCentered(g, "?", px, py + ps / 2 + 8, ps, 20, SOFT);
            }

            int tx = px + ps + 12;
            badge.setBounds(tx, 9, 22, 22);
            g.setColor(FIELD);
            g.fillOval(badge.x, badge.y, badge.width, badge.height);
            g.setColor(alpha(team, 200));
            g.setStroke(new BasicStroke(1.5f));
            g.drawOval(badge.x, badge.y, badge.width, badge.height);
            drawCentered(g, String.valueOf(order), badge.x, badge.y + 16, badge.width, 12, TEXT);

            String sub = filled ? brawler.getRole().label.toUpperCase(Locale.ROOT)
                       : picking ? "PICKING NOW" : friendly ? "WAITING" : "ENEMY · WAITING";
            g.setFont(font(10));
            g.setColor(picking && !filled ? GOLD : filled ? brawler.getRole().color : SOFT);
            g.drawString(sub, badge.x + badge.width + 8, badge.y + 15);

            String name = filled ? brawler.getName() : friendly ? "Pick " + order : "Enemy pick " + order;
            g.setFont(font(filled ? 18 : 15));
            FontMetrics fm = g.getFontMetrics();
            name = ellipsize(fm, name, w - tx - 44);
            g.setColor(filled ? TEXT : SOFT);
            g.drawString(name, tx, h - 17);

            if (me) {
                g.setColor(PURPLE);
                g.fill(new RoundRectangle2D.Float(w - 50, 9, 38, 17, 17, 17));
                drawCentered(g, "YOU", w - 50, 21, 38, 10, Color.WHITE);
            }
            if (filled) {
                int cx = w - 30, cy = h - 32;
                g.setColor(GREEN);
                g.setStroke(new BasicStroke(2.2f, BasicStroke.CAP_ROUND, BasicStroke.JOIN_ROUND));
                g.drawPolyline(new int[] { cx, cx + 5, cx + 13 }, new int[] { cy + 6, cy + 11, cy + 1 }, 3);
            }
            g.dispose();
        }
    }

    /** A square brawler tile in the draft grid. */
    static class BrawlerTile extends JComponent
    {
        static final int FREE = 0, ALLY = 1, ENEMY = 2, BANNED = 3;

        interface TileListener { void tileClicked(Brawler b, boolean rightClick); }

        private final Brawler brawler;
        private int state, rank;
        private boolean hover, target;

        BrawlerTile(Brawler b, TileListener listener)
        {
            brawler = b;
            setPreferredSize(new Dimension(78, 98));
            setMinimumSize(new Dimension(50, 70));
            setToolTipText(b.getName() + "  -  " + b.getRarity().label + " " + b.getRole().label);
            setCursor(Cursor.getPredefinedCursor(Cursor.HAND_CURSOR));
            addMouseListener(new MouseAdapter() {
                public void mouseEntered(MouseEvent e) { hover = true; repaint(); }
                public void mouseExited(MouseEvent e) { hover = false; repaint(); }
                public void mousePressed(MouseEvent e)
                {
                    listener.tileClicked(brawler, SwingUtilities.isRightMouseButton(e) || e.isControlDown());
                }
            });
        }

        void setState(int s) { if (s != state) { state = s; repaint(); } }
        void setRank(int r) { if (r != rank) { rank = r; repaint(); } }
        void setTarget(boolean t) { if (t != target) { target = t; repaint(); } }

        /** Portrait: face picture if loaded, otherwise initials; tinted by rarity with a rarity bar. Shared by all views. */
        static void paintPortrait(Graphics2D g, Brawler b, int x, int y, int size)
        {
            float arc = Math.max(8, size / 6f);
            RoundRectangle2D box = new RoundRectangle2D.Float(x, y, size, size, arc, arc);
            Color rc = b.getRarity().color;
            g.setPaint(new GradientPaint(x, y, mix(rc, CARD_HI, 0.62f), x, y + size, mix(rc, BG, 0.82f)));
            g.fill(box);
            Shape oldClip = g.getClip();
            g.clip(box);
            double sx = g.getTransform().getScaleX();
            BufferedImage face = FaceLoader.scaled(b, size, sx);
            if (face != null) {
                int dw = (int) Math.round(face.getWidth() / sx), dh = (int) Math.round(face.getHeight() / sx);
                g.drawImage(face, x + (size - dw) / 2, y + (size - dh) / 2, dw, dh, null);
            } else {
                String ini = b.initials;
                g.setFont(font(Math.max(10, size * 3 / 8)));
                FontMetrics fm = g.getFontMetrics();
                g.setColor(mix(rc, Color.WHITE, 0.45f));
                g.drawString(ini, x + (size - fm.stringWidth(ini)) / 2, y + (size + fm.getAscent() - fm.getDescent()) / 2);
            }
            g.setColor(rc);
            g.fillRect(x, y + size - Math.max(3, size / 28), size, Math.max(3, size / 28));
            g.setClip(oldClip);
            g.setColor(new Color(255, 255, 255, 26));
            g.setStroke(new BasicStroke(1f));
            g.draw(new RoundRectangle2D.Float(x + 0.5f, y + 0.5f, size - 1, size - 1, arc, arc));
        }

        @Override
        protected void paintComponent(Graphics g0)
        {
            Graphics2D g = smooth(g0);
            int w = getWidth();
            int size = Math.min(w - 6, getHeight() - 22);
            int x = (w - size) / 2, y = 3 - (hover && state == FREE ? 1 : 0);
            float arc = Math.max(8, size / 6f);
            RoundRectangle2D box = new RoundRectangle2D.Float(x, y, size, size, arc, arc);

            paintPortrait(g, brawler, x, y, size);
            boolean taken = state != FREE;
            if (taken) {
                g.setColor(new Color(8, 10, 14, state == BANNED ? 200 : 150));
                g.fill(box);
                Color c = state == ALLY ? BLUE : state == ENEMY ? RED : new Color(0x9AA3B5);
                if (state == BANNED) {
                    g.setColor(alpha(RED, 220));
                    g.setStroke(new BasicStroke(3f, BasicStroke.CAP_ROUND, BasicStroke.JOIN_ROUND));
                    int r = size / 5, cx = x + size / 2, cy = y + size / 2 - 4;
                    g.drawOval(cx - r, cy - r, 2 * r, 2 * r);
                    g.drawLine(cx - r * 7 / 10, cy + r * 7 / 10, cx + r * 7 / 10, cy - r * 7 / 10);
                } else {
                    g.setColor(c);
                    g.setStroke(new BasicStroke(2f));
                    g.draw(new RoundRectangle2D.Float(x + 1, y + 1, size - 2, size - 2, arc, arc));
                }
                String t = state == ALLY ? "PICKED" : state == ENEMY ? "ENEMY" : "BANNED";
                g.setFont(font(10));
                int tw = g.getFontMetrics().stringWidth(t) + 12;
                g.setColor(state == BANNED ? alpha(RED, 220) : c);
                g.fill(new RoundRectangle2D.Float(x + (size - tw) / 2f, y + size - 22, tw, 16, 16, 16));
                drawCentered(g, t, x + (size - tw) / 2, y + size - 10, tw, 10, Color.WHITE);
            }
            if (target && !taken) {
                g.setColor(alpha(Color.WHITE, 60));
                g.setStroke(new BasicStroke(5f));
                g.draw(box);
                g.setColor(Color.WHITE);
                g.setStroke(new BasicStroke(2f));
                g.draw(box);
                g.fill(new RoundRectangle2D.Float(x + 4, y + 4, 40, 15, 15, 15));
                drawCentered(g, "ENTER", x + 4, y + 15, 40, 9, BG);
            } else if (rank > 0 && !taken) {
                g.setColor(GOLD);
                g.setStroke(new BasicStroke(2f));
                g.draw(new RoundRectangle2D.Float(x + 1, y + 1, size - 2, size - 2, arc, arc));
            } else if (hover) {
                g.setColor(new Color(255, 255, 255, 150));
                g.setStroke(new BasicStroke(1.5f));
                g.draw(new RoundRectangle2D.Float(x + 0.75f, y + 0.75f, size - 1.5f, size - 1.5f, arc, arc));
            }
            if (rank > 0 && !taken) {
                g.setColor(GOLD);
                g.fillOval(x + size - 22, y + 3, 19, 19);
                drawCentered(g, String.valueOf(rank), x + size - 22, y + 17, 19, 11, new Color(0x1A1406));
            }
            g.setFont(font(11));
            FontMetrics fm = g.getFontMetrics();
            String n = ellipsize(fm, brawler.getName(), w - 4);
            g.setColor(taken ? SOFT : TEXT);
            g.drawString(n, (w - fm.stringWidth(n)) / 2, y + size + 15);
            g.dispose();
        }
    }

    /** One suggestion in the right panel. Painted directly (no HTML) so it updates instantly. */
    static class SuggestionRow extends JComponent
    {
        private final int rank;
        private Recommender.Suggestion s;
        private boolean hover;

        SuggestionRow(int rank, java.util.function.Consumer<Brawler> onPick)
        {
            this.rank = rank;
            setCursor(Cursor.getPredefinedCursor(Cursor.HAND_CURSOR));
            setPreferredSize(new Dimension(320, 72));
            addMouseListener(new MouseAdapter() {
                public void mousePressed(MouseEvent e) { if (s != null) onPick.accept(s.brawler); }
                public void mouseEntered(MouseEvent e) { hover = true; repaint(); }
                public void mouseExited(MouseEvent e) { hover = false; repaint(); }
            });
        }

        void setSuggestion(Recommender.Suggestion s)
        {
            this.s = s;
            setToolTipText(s == null ? null : "Click (or Ctrl+" + rank + ") to lock " + s.brawler.getName() + " for your team");
            repaint();
        }

        @Override
        protected void paintComponent(Graphics g0)
        {
            if (s == null) return;
            Graphics2D g = smooth(g0);
            int w = getWidth(), h = getHeight();
            RoundRectangle2D bg = new RoundRectangle2D.Float(0.5f, 0.5f, w - 1, h - 1, 12, 12);
            g.setColor(hover ? CARD_HI : CARD);
            g.fill(bg);
            g.setColor(rank == 1 ? alpha(GOLD, 170) : LINE);
            g.setStroke(new BasicStroke(1f));
            g.draw(bg);

            g.setFont(font(13));
            g.setColor(rank <= 3 ? GOLD : SOFT);
            String rk = String.valueOf(rank);
            g.drawString(rk, 14 - g.getFontMetrics().stringWidth(rk) / 2, h / 2 + 5);

            int ps = Math.min(50, h - 14);
            int px = 26, py = (h - ps) / 2;
            BrawlerTile.paintPortrait(g, s.brawler, px, py, ps);

            int tx = px + ps + 12, tw = w - tx - 10;
            String sc = String.format("%+.1f", s.score);
            g.setFont(font(13));
            FontMetrics fs = g.getFontMetrics();
            g.setColor(s.score >= 0 ? new Color(0x6FD3A8) : new Color(0xF08A92));
            g.drawString(sc, w - 10 - fs.stringWidth(sc), 20);

            g.setFont(font(14));
            FontMetrics fm = g.getFontMetrics();
            String name = ellipsize(fm, s.brawler.getName(), tw - fs.stringWidth(sc) - 80);
            g.setColor(TEXT);
            g.drawString(name, tx, 20);
            g.setFont(font(10));
            g.setColor(s.brawler.getRole().color);
            g.drawString(s.brawler.getRole().label.toUpperCase(Locale.ROOT), tx + fm.stringWidth(name) + 8, 19);

            g.setFont(plain(11));
            fm = g.getFontMetrics();
            int yy = 36;
            for (Recommender.Reason r : s.top(3)) {
                g.setColor(r.value >= 0 ? GREEN : RED);
                g.fillOval(tx, yy - 6, 5, 5);
                g.setColor(new Color(0xB9C1D1));
                g.drawString(ellipsize(fm, r.text, tw - 10), tx + 10, yy);
                yy += 13;
            }
            g.dispose();
        }
    }

    // ===================================================================
    //  Model
    // ===================================================================

    static final class Brawler implements Comparable<Brawler>
    {
        enum Role
        {
            TANK("Tank", 0xC9A24A), ASSASSIN("Assassin", 0xB06AD6), DAMAGE("Damage Dealer", 0xD9705A),
            SHARPSHOOTER("Marksman", 0x4FA3D9), ARTILLERY("Artillery", 0x74B86A), CONTROLLER("Controller", 0x6C86E0),
            SUPPORT("Support", 0x3DB8A8);
            final String label;
            final Color color;
            Role(String l, int c) { label = l; color = new Color(c); }

            /** Order of the class sections in the brawler grids. */
            static final Role[] ORDER = { DAMAGE, TANK, ASSASSIN, SHARPSHOOTER, ARTILLERY, CONTROLLER, SUPPORT };

            static Role parse(String s)
            {
                if (s == null) return null;
                switch (Brawler.key(s)) {
                    case "tank": return TANK;
                    case "assassin": return ASSASSIN;
                    case "damage": case "damagedealer": return DAMAGE;
                    case "marksman": case "sharpshooter": return SHARPSHOOTER;
                    case "artillery": case "thrower": return ARTILLERY;
                    case "controller": return CONTROLLER;
                    case "support": return SUPPORT;
                    default: return null;
                }
            }
        }

        enum Rarity
        {
            STARTING("Starting", 0x8FB8D6), RARE("Rare", 0x5DBB63), SUPER_RARE("Super Rare", 0x4A8BE0),
            EPIC("Epic", 0xA66BE0), MYTHIC("Mythic", 0xE05A6E), LEGENDARY("Legendary", 0xE3B341),
            ULTRA_LEGENDARY("Ultra Legendary", 0xE88A3A);
            final String label;
            final Color color;
            Rarity(String l, int c) { label = l; color = new Color(c); }

            static Rarity parse(String s)
            {
                if (s == null) return null;
                switch (Brawler.key(s)) {
                    case "common": case "starting": case "starter": return STARTING;
                    case "rare": return RARE;
                    case "superrare": return SUPER_RARE;
                    case "epic": return EPIC;
                    case "mythic": return MYTHIC;
                    case "legendary": return LEGENDARY;
                    case "ultralegendary": return ULTRA_LEGENDARY;
                    default: return null;
                }
            }
        }

        /** Every brawler ever seen, by key. Objects are never replaced, so the UI can keep references. */
        static final Map<String, Brawler> REG = new LinkedHashMap<>();

        final String name, key, initials;
        private Rarity rarity;
        private Role role;
        String imageUrl;
        boolean official;   // class/rarity came from the online list
        int id;             // index in Db.cur.list

        private Brawler(String name, Rarity rarity, Role role)
        {
            this.name = name;
            this.key = key(name);
            this.rarity = rarity;
            this.role = role;
            this.initials = makeInitials(name);
        }

        static String key(String s)
        {
            StringBuilder sb = new StringBuilder(s.length());
            for (int i = 0; i < s.length(); i++) {
                char c = Character.toLowerCase(s.charAt(i));
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.append(c);
            }
            return sb.toString();
        }

        static Brawler define(String name, Rarity r, Role role)
        {
            Brawler b = REG.get(key(name));
            if (b == null) {
                REG.put(key(name), b = new Brawler(name, r, role));
            } else if (!b.official) {
                b.rarity = r;
                b.role = role;
            }
            return b;
        }

        /** From the online list: official class and rarity win. Returns true if new. */
        static boolean mergeOnline(String name, String rarity, String cls, String imageUrl)
        {
            Rarity r = Rarity.parse(rarity);
            Role role = Role.parse(cls);
            Brawler b = REG.get(key(name));
            if (b == null) {
                if (r == null || role == null) return false;
                REG.put(key(name), b = new Brawler(name, r, role));
                b.official = true;
                b.imageUrl = imageUrl;
                return true;
            }
            if (r != null) b.rarity = r;
            if (role != null) b.role = role;
            if (r != null && role != null) b.official = true;
            if (imageUrl != null) b.imageUrl = imageUrl;
            return false;
        }

        String getName() { return name; }
        Rarity getRarity() { return rarity; }
        Role getRole() { return role; }

        private static String makeInitials(String name)
        {
            String[] parts = name.split("[^A-Za-z0-9]+");
            StringBuilder sb = new StringBuilder();
            for (String p : parts) {
                if (!p.isEmpty()) sb.append(Character.toUpperCase(p.charAt(0)));
                if (sb.length() == 2) return sb.toString();
            }
            String clean = name.replaceAll("[^A-Za-z0-9]", "");
            if (clean.length() >= 2) return clean.substring(0, 1).toUpperCase() + clean.substring(1, 2).toLowerCase();
            return clean.toUpperCase();
        }

        @Override
        public int compareTo(Brawler o)
        {
            int r = rarity.compareTo(o.rarity);
            return r != 0 ? r : name.compareToIgnoreCase(o.name);
        }

        @Override
        public String toString() { return name; }
    }

    /** Which brawlers you own / have maxed, plus buffies. Saved locally and (optionally) to Google Drive. */
    static final class Owned
    {
        static final File FILE = new File(HOME, "collection.txt");
        private static final Map<String, int[]> M = new HashMap<>();   // key -> {own 0 none/1 owned/2 maxed/3 season-free, buffies 0-3}
        static long updated;

        static int own(Brawler b) { int[] v = M.get(b.key); return v == null ? 0 : v[0]; }
        static int buffies(Brawler b) { int[] v = M.get(b.key); return v == null ? 0 : v[1]; }
        static boolean owns(Brawler b) { return own(b) > 0 || Db.cur.isFree(b); }
        static boolean ready(Brawler b) { return own(b) >= 2 || Db.cur.isFree(b); }

        static boolean anyMaxed()
        {
            for (int[] v : M.values()) if (v[0] >= 2) return true;
            return false;
        }

        static void put(Brawler b, int own, int buffies)
        {
            if (own == 0 && buffies == 0) M.remove(b.key);
            else M.put(b.key, new int[] { own, buffies });
        }

        /** Call after edits: saves to disk now and queues a Google Drive upload. */
        static void changed()
        {
            updated = System.currentTimeMillis();
            String text = serialize();
            try { write(FILE, text); } catch (IOException ignored) { }
            Google.pushLater(text);
        }

        static String summary()
        {
            int owned = 0, maxed = 0, season = 0;
            for (int[] v : M.values()) { if (v[0] > 0) owned++; if (v[0] == 2) maxed++; if (v[0] == 3) season++; }
            return owned == 0 ? "My Brawlers not set up yet"
                : owned + " owned  \u00b7  " + maxed + " maxed  \u00b7  " + season + "/6 season";
        }

        static String serialize()
        {
            StringBuilder sb = new StringBuilder("updated=").append(updated).append('\n');
            List<String> keys = new ArrayList<>(M.keySet());
            Collections.sort(keys);
            for (String k : keys) { int[] v = M.get(k); sb.append(k).append('|').append(v[0]).append('|').append(v[1]).append('\n'); }
            return sb.toString();
        }

        static long updatedOf(String text)
        {
            Matcher m = Pattern.compile("^updated=(\\d+)", Pattern.MULTILINE).matcher(text);
            return m.find() ? Long.parseLong(m.group(1)) : 0;
        }

        static void apply(String text, boolean saveLocal)
        {
            M.clear();
            updated = updatedOf(text);
            for (String line : text.split("\n")) {
                String[] p = line.trim().split("\\|");
                if (p.length == 3) M.put(p[0], new int[] { parseInt(p[1], 0), parseInt(p[2], 0) });
            }
            if (saveLocal) {
                try { write(FILE, text); } catch (IOException ignored) { }
            }
        }

        static void load()
        {
            try { if (FILE.exists()) apply(read(FILE), false); } catch (IOException ignored) { }
        }
    }

    /** Small key/value settings file in ~/.brawldrafthelper */
    static final class Settings
    {
        static final File FILE = new File(HOME, "settings.properties");
        private static final Properties P = new Properties();

        static void load()
        {
            try (Reader r = Files.newBufferedReader(FILE.toPath(), StandardCharsets.UTF_8)) { P.load(r); } catch (IOException ignored) { }
        }

        static String get(String k, String d) { return P.getProperty(k, d); }

        static synchronized void set(String k, String v)
        {
            if (Objects.equals(P.getProperty(k), v)) return;
            if (v == null) P.remove(k); else P.setProperty(k, v);
            HOME.mkdirs();
            try (Writer w = Files.newBufferedWriter(FILE.toPath(), StandardCharsets.UTF_8)) {
                P.store(w, "Brawl Draft Helper settings");
            } catch (IOException ignored) { }
        }
    }

    // ===================================================================
    //  Knowledge base: parsed from the data file, then compiled into arrays
    //  so scoring a draft is just array lookups.
    // ===================================================================

    static final class Db
    {
        enum Trait
        {
            OPEN("Open / long sightlines"), WALLS("Lots of walls / cover"), BUSHES("Lots of bushes");
            final String label;
            Trait(String l) { label = l; }

            static Trait parse(String s)
            {
                switch (Brawler.key(s)) {
                    case "open": return OPEN;
                    case "walls": case "wall": case "cover": return WALLS;
                    case "bushes": case "bush": return BUSHES;
                    default: return null;
                }
            }
        }

        static final class MapInfo
        {
            final String mode, name;
            EnumSet<Trait> traits;      // null = unknown (app asks)
            final boolean ranked, other;
            final List<String> best = new ArrayList<>();
            boolean[] bestArr = new boolean[0];

            MapInfo(String mode, String name, EnumSet<Trait> traits, boolean ranked)
            {
                this.mode = mode;
                this.name = name;
                this.traits = traits;
                this.ranked = ranked;
                this.other = name.equals(OTHER_MAP);
            }

            @Override
            public String toString() { return ranked ? "\u2605 " + name : name; }
        }

        static final class ModeInfo
        {
            final String name;
            final EnumSet<Brawler.Role> roles = EnumSet.noneOf(Brawler.Role.class);
            final List<String> meta = new ArrayList<>();
            boolean[] metaArr = new boolean[0];
            final List<MapInfo> maps = new ArrayList<>();
            ModeInfo(String n) { name = n; }
        }

        static final String OTHER_MAP = "Other / not listed...";
        static Db cur;

        String version = "?", source = "built-in";
        final List<String> parseWarnings = new ArrayList<>();
        final List<String> warnings = new ArrayList<>();
        final Map<String, String> alias = new HashMap<>();
        final Map<String, List<String>> groups = new HashMap<>();
        final List<List<String>[]> counterRules = new ArrayList<>();
        final LinkedHashMap<String, ModeInfo> modes = new LinkedHashMap<>();
        final Map<String, Integer> tier = new HashMap<>();
        final List<String> bushNames = new ArrayList<>(), freeNames = new ArrayList<>();

        // compiled
        List<Brawler> list = new ArrayList<>();
        boolean[][] counter = new boolean[0][0];   // counter[a][b] = a counters b
        int[][] counteredBy = new int[0][];
        int[] tierOf = new int[0];
        boolean[] bush = new boolean[0], free = new boolean[0];
        private Map<String, String[]> searchWords = new HashMap<>();

        static File userFile() { return new File(HOME, "draftdata.txt"); }

        /** Loads the built-in data, then your own data file instead if you have one. */
        static void reload()
        {
            Db d = new Db();
            d.parse(DEFAULT_DATA);
            d.source = "built-in";
            File f = userFile();
            if (f.exists()) {
                try {
                    Db u = new Db();
                    u.parse(read(f));
                    if (!u.modes.isEmpty()) { u.source = "your data file"; d = u; }
                } catch (IOException ignored) { }
            }
            d.addSavedCustomMaps();
            d.finishModes();
            d.compile();
            cur = d;
        }

        static String validate(String text)
        {
            if (text.trim().startsWith("<")) return "it looks like a web page, not a text file (use the 'raw' link)";
            Db d = new Db();
            d.parse(text);
            if (d.modes.isEmpty()) return "no 'mode' lines found";
            return null;
        }

        // ------------------------------------------------------------ parsing

        @SuppressWarnings("unchecked")
        void parse(String text)
        {
            int ln = 0;
            for (String raw : text.split("\r?\n")) {
                ln++;
                String line = raw.trim();
                if (line.isEmpty() || line.startsWith("#")) continue;
                int sp = line.indexOf(' ');
                String cmd = (sp < 0 ? line : line.substring(0, sp)).toLowerCase(Locale.ROOT);
                String rest = sp < 0 ? "" : line.substring(sp + 1).trim();
                String[] f = rest.split("\\|");
                for (int i = 0; i < f.length; i++) f[i] = f[i].trim();
                try {
                    switch (cmd) {
                        case "version": version = rest; break;
                        case "brawler":
                        case "brawlers": {
                            // brawlers Rarity | Class | Name, Name...     (or: brawler Name | Rarity | Class)
                            Brawler.Rarity r = Brawler.Rarity.parse(f[0]);
                            if (r != null) {
                                Brawler.Role role = Brawler.Role.parse(f[1]);
                                for (String n : names(f[2])) Brawler.define(n, r, Objects.requireNonNull(role));
                            } else {
                                Brawler.define(f[0], Objects.requireNonNull(Brawler.Rarity.parse(f[1])),
                                               Objects.requireNonNull(Brawler.Role.parse(f[2])));
                            }
                            break;
                        }
                        case "alias": {
                            String[] p = rest.split("=");
                            for (String a : names(p[0])) alias.put(Brawler.key(a), Brawler.key(p[1]));
                            break;
                        }
                        case "group": {
                            String[] p = rest.split("=", 2);
                            groups.put(Brawler.key(p[0]), names(p[1]));
                            break;
                        }
                        case "counter": {
                            String[] p = rest.split(">", 2);
                            counterRules.add(new List[] { names(p[0]), names(p[1]) });
                            break;
                        }
                        case "mode": {
                            ModeInfo m = modes.computeIfAbsent(f[0], ModeInfo::new);
                            if (f.length > 1) for (String r : names(f[1])) {
                                Brawler.Role role = Brawler.Role.parse(r);
                                if (role != null) m.roles.add(role);
                            }
                            if (f.length > 2) m.meta.addAll(names(f[2]));
                            break;
                        }
                        case "tier": {
                            int v;
                            switch (f[0].toUpperCase(Locale.ROOT)) {
                                case "S": v = 3; break;
                                case "A": v = 2; break;
                                case "B": v = 1; break;
                                case "C": v = 0; break;
                                default: v = -1; break;
                            }
                            for (String n : names(f[1])) tier.put(Brawler.key(n), v);
                            break;
                        }
                        case "bush": bushNames.addAll(names(rest)); break;
                        case "free": freeNames.addAll(names(rest)); break;
                        case "map": {
                            // map Mode | Name | traits | ranked | best: a, b
                            ModeInfo m = modes.computeIfAbsent(f[0], ModeInfo::new);
                            EnumSet<Trait> t = null;
                            boolean ranked = false;
                            List<String> best = new ArrayList<>();
                            for (int i = 2; i < f.length; i++) {
                                String s = f[i];
                                if (s.equalsIgnoreCase("ranked")) ranked = true;
                                else if (s.toLowerCase(Locale.ROOT).startsWith("best:")) best.addAll(names(s.substring(5)));
                                else {
                                    t = EnumSet.noneOf(Trait.class);
                                    for (String x : names(s)) {
                                        Trait tr = Trait.parse(x);
                                        if (tr != null) t.add(tr);
                                    }
                                }
                            }
                            MapInfo mi = new MapInfo(f[0], f[1], t, ranked);
                            mi.best.addAll(best);
                            m.maps.add(mi);
                            break;
                        }
                        default: parseWarnings.add("line " + ln + ": unknown command '" + cmd + "'");
                    }
                } catch (RuntimeException e) {
                    parseWarnings.add("line " + ln + ": couldn't read '" + line + "'");
                }
            }
        }

        private static List<String> names(String csv)
        {
            List<String> out = new ArrayList<>();
            for (String s : csv.split(",")) if (!s.trim().isEmpty()) out.add(s.trim());
            return out;
        }

        private void finishModes()
        {
            for (ModeInfo m : modes.values()) {
                // ranked maps first, then the rest, then "Other"
                m.maps.removeIf(x -> x.other);
                m.maps.sort((a, b) -> Boolean.compare(b.ranked, a.ranked));
                m.maps.add(new MapInfo(m.name, OTHER_MAP, null, false));
            }
        }

        private void addSavedCustomMaps()
        {
            for (String k : Settings.P.stringPropertyNames()) {
                if (!k.startsWith("map.")) continue;
                String[] p = k.substring(4).split("\\.", 2);
                if (p.length < 2) continue;
                String mode = p[0].replace('_', ' '), name = p[1].replace('_', ' ');
                ModeInfo m = modes.get(mode);
                if (m == null) continue;
                EnumSet<Trait> t = traitsFrom(Settings.get(k, ""));
                MapInfo known = null;
                for (MapInfo mi : m.maps) if (mi.name.equalsIgnoreCase(name)) known = mi;
                if (known == null) m.maps.add(new MapInfo(mode, name, t, false));
                else if (known.traits == null) known.traits = t;
            }
        }

        static EnumSet<Trait> traitsFrom(String s)
        {
            EnumSet<Trait> t = EnumSet.noneOf(Trait.class);
            for (String x : names(s)) { Trait tr = Trait.parse(x); if (tr != null) t.add(tr); }
            return t;
        }

        static void saveCustomTraits(MapInfo m)
        {
            StringBuilder sb = new StringBuilder();
            for (Trait t : m.traits) sb.append(sb.length() > 0 ? "," : "").append(t.name().toLowerCase(Locale.ROOT));
            Settings.set("map." + m.mode.replace(' ', '_') + "." + m.name.replace(' ', '_'), sb.toString());
        }

        MapInfo addCustomMap(String mode, String name, EnumSet<Trait> t)
        {
            ModeInfo m = modes.get(mode);
            for (MapInfo mi : m.maps) if (mi.name.equalsIgnoreCase(name)) { mi.traits = t; saveCustomTraits(mi); return mi; }
            MapInfo mi = new MapInfo(mode, name, t, false);
            m.maps.add(m.maps.size() - 1, mi);
            saveCustomTraits(mi);
            return mi;
        }

        // ------------------------------------------------------------ compile

        private Brawler resolve(String name)
        {
            String k = Brawler.key(name);
            Brawler b = Brawler.REG.get(k);
            if (b == null && alias.containsKey(k)) b = Brawler.REG.get(alias.get(k));
            return b;
        }

        private List<Brawler> expand(List<String> names, Set<String> missing)
        {
            List<Brawler> out = new ArrayList<>();
            for (String n : names) {
                if (n.startsWith("@")) {
                    List<String> g = groups.get(Brawler.key(n));
                    if (g == null) { missing.add("group " + n); continue; }
                    out.addAll(expand(g, missing));
                } else {
                    Brawler b = resolve(n);
                    if (b == null) missing.add(n); else out.add(b);
                }
            }
            return out;
        }

        /** Turns the name-based rules into arrays indexed by brawler id. Run again when brawlers are added. */
        void compile()
        {
            list = new ArrayList<>(Brawler.REG.values());
            Collections.sort(list);
            int n = list.size();
            for (int i = 0; i < n; i++) list.get(i).id = i;
            Set<String> missing = new TreeSet<>(String.CASE_INSENSITIVE_ORDER);

            counter = new boolean[n][n];
            for (List<String>[] rule : counterRules) {
                List<Brawler> who = expand(rule[0], missing), victims = expand(rule[1], missing);
                for (Brawler a : who) for (Brawler b : victims) if (a != b) counter[a.id][b.id] = true;
            }
            counteredBy = new int[n][];
            for (int b = 0; b < n; b++) {
                int c = 0;
                for (int a = 0; a < n; a++) if (counter[a][b]) c++;
                counteredBy[b] = new int[c];
                c = 0;
                for (int a = 0; a < n; a++) if (counter[a][b]) counteredBy[b][c++] = a;
            }

            tierOf = new int[n];
            Arrays.fill(tierOf, Integer.MIN_VALUE);
            for (Map.Entry<String, Integer> e : tier.entrySet()) {
                Brawler b = resolve(e.getKey());
                if (b == null) missing.add(e.getKey()); else tierOf[b.id] = e.getValue();
            }
            bush = mark(bushNames, missing);
            free = mark(freeNames, missing);
            for (ModeInfo m : modes.values()) {
                m.metaArr = mark(m.meta, missing);
                for (MapInfo mi : m.maps) mi.bestArr = mark(mi.best, missing);
            }

            searchWords = new HashMap<>();
            for (Brawler b : list) {
                List<String> w = new ArrayList<>();
                for (String p : b.name.split("[^A-Za-z0-9]+")) if (!p.isEmpty()) w.add(p.toLowerCase(Locale.ROOT));
                for (Map.Entry<String, String> a : alias.entrySet()) if (a.getValue().equals(b.key)) w.add(a.getKey());
                searchWords.put(b.key, w.toArray(new String[0]));
            }
            warnings.clear();
            warnings.addAll(parseWarnings);
            for (String m : missing) warnings.add(m);
        }

        private boolean[] mark(List<String> names, Set<String> missing)
        {
            boolean[] arr = new boolean[list.size()];
            for (Brawler b : expand(names, missing)) arr[b.id] = true;
            return arr;
        }

        // ------------------------------------------------------------ queries

        boolean isFree(Brawler b) { return b.id < free.length && free[b.id] && list.get(b.id) == b; }

        /** Brawlers matching a typed key, best matches first (exact, then prefix, then word/alias, then anywhere). */
        List<Brawler> search(String q)
        {
            if (q.isEmpty()) return list;
            List<Brawler> out = new ArrayList<>();
            int[] score = new int[list.size()];
            for (Brawler b : list) {
                int s = -1;
                if (b.key.equals(q)) s = 0;
                else if (b.key.startsWith(q)) s = 1;
                else {
                    for (String w : searchWords.getOrDefault(b.key, new String[0])) if (w.startsWith(q)) { s = 2; break; }
                    if (s < 0 && b.key.contains(q)) s = 3;
                    if (s < 0 && q.length() >= 3 && Brawler.key(b.getRole().label).startsWith(q)) s = 4;
                }
                if (s >= 0) { score[b.id] = s; out.add(b); }
            }
            out.sort((a, b) -> score[a.id] != score[b.id] ? score[a.id] - score[b.id] : a.compareTo(b));
            return out;
        }

        static String describe(EnumSet<Trait> t)
        {
            if (t == null) return "unknown map type";
            if (t.isEmpty()) return "Balanced";
            StringBuilder sb = new StringBuilder();
            for (Trait m : t) sb.append(sb.length() > 0 ? " + " : "").append(m == Trait.OPEN ? "Open" : m == Trait.WALLS ? "Walls" : "Bushes");
            return sb.toString();
        }

        static int mapRoleBonus(EnumSet<Trait> t, Brawler.Role r)
        {
            if (t == null) return 0;
            int v = 0;
            if (t.contains(Trait.OPEN)) {
                switch (r) {
                    case SHARPSHOOTER: v += 3; break;
                    case CONTROLLER: v += 1; break;
                    case ARTILLERY: case ASSASSIN: case TANK: v -= 2; break;
                    default: break;
                }
            }
            if (t.contains(Trait.WALLS)) {
                switch (r) {
                    case ARTILLERY: v += 3; break;
                    case ASSASSIN: case TANK: v += 1; break;
                    case SHARPSHOOTER: v -= 1; break;
                    default: break;
                }
            }
            if (t.contains(Trait.BUSHES) && (r == Brawler.Role.TANK || r == Brawler.Role.ASSASSIN)) v += 2;
            return v;
        }

        // Row = your class, column = enemy class. Positive = you have the edge.
        // Order: TANK, ASSASSIN, DAMAGE, MARKSMAN, ARTILLERY, CONTROLLER, SUPPORT
        static final int[][] ROLE_MATCHUP = {
            { 0,  1, -1,  1, -2, -2,  0 },
            {-2,  0, -1,  3,  3, -2,  1 },
            { 2,  1,  0, -1,  0,  0,  0 },
            {-1, -3,  1,  0,  2,  1,  1 },
            { 2, -3,  0, -2,  0,  1,  0 },
            { 2,  2,  0, -1, -1,  0,  0 },
            { 0, -1,  0, -1,  0,  0,  0 },
        };
    }

    // ===================================================================
    //  Recommender
    // ===================================================================

    static final class Recommender
    {
        enum Pool
        {
            ALL("All brawlers", "all"), OWNED("Brawlers I own", "owned only"), READY("Ranked-ready (P11)", "ranked-ready");
            final String label, shortLabel;
            Pool(String l, String s) { label = l; shortLabel = s; }
            public String toString() { return label; }
            boolean allows(Brawler b) { return this == ALL || (this == OWNED ? Owned.owns(b) : Owned.ready(b)); }
            static Pool parse(String s) { try { return valueOf(s); } catch (Exception e) { return ALL; } }
        }

        static final class Reason
        {
            final String text;
            final double value;
            Reason(String t, double v) { text = t; value = v; }
        }

        static final class Suggestion
        {
            final Brawler brawler;
            double score;
            private final List<Reason> reasons = new ArrayList<>(8);
            Suggestion(Brawler b) { brawler = b; }

            void add(String text, double v)
            {
                score += v;
                if (text != null) reasons.add(new Reason(text, v));
            }

            List<Reason> top(int n)
            {
                reasons.sort((a, b) -> Double.compare(Math.abs(b.value), Math.abs(a.value)));
                return reasons.subList(0, Math.min(n, reasons.size()));
            }
        }

        static final String[] TIER_TXT = { "C", "B", "A", "S" };

        static List<Suggestion> suggest(Db db, String mode, Db.MapInfo map, List<Brawler> allies, List<Brawler> enemies,
                                        boolean[] unavailable, int enemyLeft, boolean forMe, Pool pool, int limit)
        {
            int n = db.list.size();
            Db.ModeInfo mi = db.modes.get(mode);
            EnumSet<Db.Trait> traits = map == null ? null : map.traits;
            String where = map == null ? "this map" : map.name;
            Brawler.Role[] roles = Brawler.Role.values();

            boolean[] allyRole = new boolean[roles.length];
            for (Brawler a : allies) allyRole[a.getRole().ordinal()] = true;
            boolean front = allyRole[0] || allyRole[1];
            boolean range = allyRole[3] || allyRole[4];
            boolean util = allyRole[5] || allyRole[6];

            // ally threatened by enemy: (ally, enemy) pairs, worked out once
            List<Brawler[]> threats = new ArrayList<>();
            for (Brawler a : allies) for (Brawler e : enemies) if (db.counter[e.id][a.id]) threats.add(new Brawler[] { a, e });

            // the class-fit bonus per role doesn't depend on the brawler, so work it out once
            int[] mapBonus = new int[roles.length];
            for (Brawler.Role r : roles) mapBonus[r.ordinal()] = Db.mapRoleBonus(traits, r);
            String traitTxt = Db.describe(traits);
            boolean bushy = traits != null && traits.contains(Db.Trait.BUSHES);

            List<Suggestion> out = new ArrayList<>(n);
            for (int i = 0; i < n; i++) {
                if (unavailable[i]) continue;
                Brawler b = db.list.get(i);
                if (forMe && !pool.allows(b)) continue;
                Suggestion s = new Suggestion(b);
                Brawler.Role role = b.getRole();
                int ro = role.ordinal();

                // ---- meta
                int t = db.tierOf[i];
                if (t != Integer.MIN_VALUE) s.add(t >= 0 ? TIER_TXT[Math.min(3, t)] + "-tier in the current meta" : "Weak in the current meta",
                                                  t >= 0 ? t * 1.2 : -2);
                if (mi != null) {
                    boolean meta = i < mi.metaArr.length && mi.metaArr[i];
                    boolean roleFit = mi.roles.contains(role);
                    if (meta) s.add("Strong pick for " + mode, 4);
                    if (roleFit) s.add(meta ? null : role.label + "s do well in " + mode, meta ? 1 : 2);
                }

                // ---- map
                if (map != null && i < map.bestArr.length && map.bestArr[i]) s.add("Top pick on " + where, 3.5);
                int mb = mapBonus[ro];
                if (mb != 0) s.add(mb > 0 ? role.label + "s fit " + where + " (" + traitTxt + ")" : role.label + "s struggle on " + where, mb);
                if (bushy && db.bush[i]) s.add("Great at controlling bushes", 1.5);

                // ---- versus enemies
                for (Brawler e : enemies) {
                    if (db.counter[i][e.id]) s.add("Counters " + e.getName(), 6);
                    if (db.counter[e.id][i]) s.add("Countered by " + e.getName(), -7);
                    int m = Db.ROLE_MATCHUP[ro][e.getRole().ordinal()];
                    if (m != 0) s.add(Math.abs(m) >= 2 ? (m > 0 ? "Class edge vs " : "Class weakness vs ") + e.getName() : null, m);
                }

                // ---- with allies
                if (!allies.isEmpty()) {
                    if (allyRole[ro]) s.add("Team already has a " + role.label, -3);
                    boolean bFront = ro == 0 || ro == 1, bRange = ro == 3 || ro == 4, bUtil = ro == 5 || ro == 6;
                    if (!front && bFront) s.add("Adds frontline pressure", 2);
                    if (!range && bRange) s.add("Adds long range", 2);
                    if (!util && bUtil) s.add("Adds support / control", 2);
                    if (ro == 6 && front) s.add("Backs up your frontliner", 1.5);
                    for (Brawler[] th : threats) {
                        if (db.counter[i][th[1].id]) s.add("Protects " + th[0].getName() + " from " + th[1].getName(), 2);
                    }
                }

                // ---- blind-pick risk: counters still open for the enemy
                if (enemyLeft > 0) {
                    int open = 0;
                    for (int c : db.counteredBy[i]) if (!unavailable[c]) open++;
                    double pen = -0.35 * open * enemyLeft / 3.0;
                    s.add(pen <= -1.5 ? "Risky blind pick (" + open + " counters open)" : null, pen);
                }

                // ---- your account
                if (forMe) {
                    if (db.isFree(b) || Owned.own(b) == 3) s.add("Your free maxed brawler this season", 1.5);
                    else if (Owned.own(b) == 2) s.add("You have it at Power 11", 1.5);
                    else if (Owned.own(b) == 1) s.add("Not Power 11 - can't use it in Ranked", -4);
                    int buf = Owned.buffies(b);
                    if (buf > 0) s.add("You have " + buf + " buff" + (buf == 1 ? "y" : "ies"), 0.6 * buf);
                }
                out.add(s);
            }
            out.sort((x, y) -> Double.compare(y.score, x.score));
            return new ArrayList<>(out.subList(0, Math.min(limit, out.size())));
        }
    }

    // ===================================================================
    //  Faces + official brawler list (Brawlify), loaded in parallel and cached
    // ===================================================================

    static final class FaceLoader
    {
        static final String API = "https://api.brawlapi.com/v1/brawlers";
        static final File CACHE = HOME;
        private static final Map<String, BufferedImage> FACES = new ConcurrentHashMap<>();
        private static final Map<String, BufferedImage> SCALED = new ConcurrentHashMap<>();
        private static final Set<String> TRIED = ConcurrentHashMap.newKeySet();
        private static final ExecutorService POOL = Executors.newFixedThreadPool(6, daemon("faces"));
        private static final AtomicBoolean REPAINT_PENDING = new AtomicBoolean();
        private static final AtomicInteger FAILURES = new AtomicInteger();
        static volatile String onlineStatus = "not checked yet";

        private static final Pattern P_NAME = Pattern.compile("\\{\"id\":\\d+,\"avatarId\":\\d+,\"name\":\"((?:[^\"\\\\]|\\\\.)*)\"");
        private static final Pattern P_RARITY = Pattern.compile("\"rarity\":\\{\"id\":\\d+,\"name\":\"([^\"]+)\"");
        private static final Pattern P_CLASS = Pattern.compile("\"class\":\\{\"id\":\\d+,\"name\":\"([^\"]+)\"");
        private static final Pattern P_IMG = Pattern.compile("\"imageUrl2\":\"([^\"]+)\"");

        /** Face scaled for this size (cached per pixel size), or null if none loaded yet. */
        static BufferedImage scaled(Brawler b, int size, double devScale)
        {
            BufferedImage src = FACES.get(b.key);
            if (src == null) return null;
            int px = (int) Math.round(size * devScale);
            String k = b.key + '@' + px;
            BufferedImage img = SCALED.get(k);
            if (img == null) {
                double s = Math.max(px / (double) src.getWidth(), px / (double) src.getHeight());
                img = resize(src, Math.max(1, (int) Math.round(src.getWidth() * s)), Math.max(1, (int) Math.round(src.getHeight() * s)));
                SCALED.put(k, img);
            }
            return img;
        }

        /** Good-looking, fast downscale: halve with bilinear until close, then one final step. */
        static BufferedImage resize(BufferedImage src, int w, int h)
        {
            BufferedImage cur = src;
            int cw = src.getWidth(), ch = src.getHeight();
            do {
                cw = cw / 2 >= w ? cw / 2 : w;
                ch = ch / 2 >= h ? ch / 2 : h;
                BufferedImage tmp = new BufferedImage(cw, ch, BufferedImage.TYPE_INT_ARGB);
                Graphics2D g = tmp.createGraphics();
                g.setRenderingHint(RenderingHints.KEY_INTERPOLATION, RenderingHints.VALUE_INTERPOLATION_BILINEAR);
                g.setRenderingHint(RenderingHints.KEY_RENDERING, RenderingHints.VALUE_RENDER_QUALITY);
                g.drawImage(cur, 0, 0, cw, ch, null);
                g.dispose();
                cur = tmp;
            } while (cw != w || ch != h);
            return cur;
        }

        static void start()
        {
            POOL.execute(() -> {
                loadLocalFolder();
                // 1) cached list first so faces appear instantly, even offline
                File cached = new File(CACHE, "brawlers.json");
                if (cached.exists()) {
                    try { mergeList(read(cached)); onlineStatus = "cached copy"; } catch (IOException ignored) { }
                }
                // 2) then fresh list from the internet
                refreshOnline();
            });
        }

        static void refreshOnline()
        {
            POOL.execute(() -> {
                try {
                    byte[] data = download(API);
                    write(new File(CACHE, "brawlers.json"), new String(data, StandardCharsets.UTF_8));
                    FAILURES.set(0);
                    TRIED.clear();
                    mergeList(new String(data, StandardCharsets.UTF_8));
                    onlineStatus = "up to date";
                } catch (IOException e) {
                    if (!"cached copy".equals(onlineStatus)) onlineStatus = "offline (" + e.getMessage() + ")";
                }
            });
        }

        private static void mergeList(String json) throws IOException
        {
            List<String[]> rows = parse(json);
            if (rows.isEmpty()) return;
            try {
                SwingUtilities.invokeAndWait(() -> {
                    for (String[] r : rows) Brawler.mergeOnline(r[0], r[1], r[2], r[3]);
                    Db.cur.compile();
                    if (APP != null) APP.onBrawlersChanged();
                    loadMissingFaces();
                });
            } catch (Exception e) {
                throw new IOException(e);
            }
        }

        /** Call on the Swing thread: queues every brawler without a face. */
        static void loadMissingFaces()
        {
            for (Brawler b : Db.cur.list) {
                String url = b.imageUrl, key = b.key;
                if (url == null || FACES.containsKey(key) || !TRIED.add(key)) continue;
                POOL.execute(() -> {
                    BufferedImage img = loadCachedOrDownload(url, FAILURES.get() < 4);
                    if (img == null) { FAILURES.incrementAndGet(); TRIED.remove(key); return; }
                    // shrink big source pictures once, so all later scaling is cheap
                    if (img.getWidth() > 160) img = resize(img, 160, Math.max(1, img.getHeight() * 160 / img.getWidth()));
                    FACES.put(key, img);
                    scheduleRepaint();
                });
            }
        }

        private static void scheduleRepaint()
        {
            if (REPAINT_PENDING.compareAndSet(false, true)) {
                javax.swing.Timer t = new javax.swing.Timer(120, e -> { REPAINT_PENDING.set(false); if (APP != null) APP.repaint(); });
                t.setRepeats(false);
                SwingUtilities.invokeLater(t::start);
            }
        }

        private static void loadLocalFolder()
        {
            File[] files = new File(System.getProperty("user.dir"), "faces").listFiles();
            if (files == null) return;
            for (File f : files) {
                String n = f.getName();
                int dot = n.lastIndexOf('.');
                if (dot <= 0) continue;
                try {
                    BufferedImage img = ImageIO.read(f);
                    if (img != null) FACES.put(Brawler.key(n.substring(0, dot)), img);
                } catch (IOException ignored) { }
            }
            if (!FACES.isEmpty()) scheduleRepaint();
        }

        private static BufferedImage loadCachedOrDownload(String url, boolean allowDownload)
        {
            File f = new File(new File(CACHE, "faces"), url.replaceAll("[^A-Za-z0-9.]", "_"));
            try {
                if (f.exists()) return ImageIO.read(f);
                if (!allowDownload) return null;
                byte[] data = download(url);
                f.getParentFile().mkdirs();
                Files.write(f.toPath(), data);
                return ImageIO.read(new ByteArrayInputStream(data));
            } catch (IOException e) {
                return null;
            }
        }

        /** Rows of {name, rarity, class, imageUrl} from the Brawlify JSON. */
        static List<String[]> parse(String json)
        {
            List<String[]> rows = new ArrayList<>();
            Matcher m = P_NAME.matcher(json);
            List<Integer> starts = new ArrayList<>();
            List<String> names = new ArrayList<>();
            while (m.find()) { starts.add(m.end()); names.add(unescape(m.group(1))); }
            for (int i = 0; i < starts.size(); i++) {
                int end = i + 1 < starts.size() ? starts.get(i + 1) : json.length();
                String seg = json.substring(starts.get(i), end);
                int cut = seg.indexOf("\"starPowers\"");
                if (cut >= 0) seg = seg.substring(0, cut);
                if (seg.contains("\"released\":false")) continue;
                String img = first(seg, P_IMG);
                rows.add(new String[] { names.get(i), first(seg, P_RARITY), first(seg, P_CLASS),
                                        img == null ? null : img.replace("\\/", "/") });
            }
            return rows;
        }

        private static String first(String s, Pattern p)
        {
            Matcher m = p.matcher(s);
            return m.find() ? unescape(m.group(1)) : null;
        }

        static String unescape(String s)
        {
            if (s.indexOf('\\') < 0) return s;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.length(); i++) {
                char c = s.charAt(i);
                if (c == '\\' && i + 1 < s.length()) {
                    char n = s.charAt(++i);
                    if (n == 'u' && i + 4 < s.length()) { sb.append((char) Integer.parseInt(s.substring(i + 1, i + 5), 16)); i += 4; }
                    else sb.append(n == 'n' ? '\n' : n);
                } else sb.append(c);
            }
            return sb.toString();
        }
    }

    // ===================================================================
    //  Google sign-in (OAuth for desktop apps, with PKCE) + Google Drive
    //  "appDataFolder" storage for your brawler list. No libraries needed.
    // ===================================================================

    static final class Google
    {
        static final String AUTH = "https://accounts.google.com/o/oauth2/v2/auth";
        static final String TOKEN = "https://oauth2.googleapis.com/token";
        static final String SCOPE = "https://www.googleapis.com/auth/drive.appdata openid email";
        static final String FILES = "https://www.googleapis.com/drive/v3/files";
        static final String UPLOAD = "https://www.googleapis.com/upload/drive/v3/files";
        static final String FILE_NAME = "brawl-draft-helper-collection.txt";

        private static final ExecutorService IO = Executors.newSingleThreadExecutor(daemon("google"));
        private static final AtomicLong PUSH_GEN = new AtomicLong();
        private static volatile String access;
        private static volatile long accessExp;
        private static volatile String fileId;
        private static volatile String syncState = "";
        static volatile String lastError;

        static boolean signedIn() { return !Settings.get("google.refresh", "").isEmpty(); }

        static String status()
        {
            return Settings.get("google.email", "your account") + (syncState.isEmpty() ? "" : "  -  " + syncState);
        }

        static void signOut()
        {
            Settings.set("google.refresh", null);
            Settings.set("google.email", null);
            access = null;
            fileId = null;
            syncState = "";
        }

        /** Blocking: opens the browser, waits for Google to send us back a code, swaps it for tokens. */
        static void signIn() throws Exception
        {
            String clientId = Settings.get("google.clientId", "").trim();
            if (clientId.isEmpty()) throw new IOException("no Client ID");
            String verifier = random(48);
            String challenge = Base64.getUrlEncoder().withoutPadding().encodeToString(
                MessageDigest.getInstance("SHA-256").digest(verifier.getBytes(StandardCharsets.US_ASCII)));
            String state = random(16);

            HttpServer srv = HttpServer.create(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0), 0);
            CompletableFuture<Map<String, String>> got = new CompletableFuture<>();
            srv.createContext("/", ex -> {
                Map<String, String> q = query(ex.getRequestURI().getRawQuery());
                boolean ok = q.containsKey("code");
                String msg = ok ? "Signed in! You can close this tab and go back to Brawl Draft Helper."
                                : "Sign-in did not finish: " + q.getOrDefault("error", "no code");
                byte[] page = ("<html><body style='font-family:sans-serif;background:#1E2247;color:white;"
                    + "text-align:center;padding-top:80px'><h2>" + msg.replace("<", "&lt;") + "</h2></body></html>")
                    .getBytes(StandardCharsets.UTF_8);
                ex.getResponseHeaders().set("Content-Type", "text/html; charset=utf-8");
                ex.sendResponseHeaders(200, page.length);
                try (OutputStream o = ex.getResponseBody()) { o.write(page); }
                if (ok || q.containsKey("error")) got.complete(q);
            });
            srv.start();
            try {
                String redirect = "http://127.0.0.1:" + srv.getAddress().getPort();
                String url = AUTH + "?" + form("client_id", clientId, "redirect_uri", redirect, "response_type", "code",
                    "scope", SCOPE, "code_challenge", challenge, "code_challenge_method", "S256", "state", state,
                    "access_type", "offline", "prompt", "consent");
                if (Desktop.isDesktopSupported() && Desktop.getDesktop().isSupported(Desktop.Action.BROWSE)) {
                    Desktop.getDesktop().browse(URI.create(url));
                } else {
                    throw new IOException("can't open a browser on this computer");
                }
                Map<String, String> q = got.get(5, TimeUnit.MINUTES);
                if (q.containsKey("error")) throw new IOException(q.get("error"));
                if (!state.equals(q.get("state"))) throw new IOException("security check failed, try again");
                String body = post(TOKEN, form("code", q.get("code"), "client_id", clientId,
                    "client_secret", Settings.get("google.clientSecret", ""), "redirect_uri", redirect,
                    "grant_type", "authorization_code", "code_verifier", verifier));
                takeToken(body);
                String refresh = json(body, "refresh_token");
                if (refresh == null) throw new IOException("Google didn't return a refresh token");
                String email = "your Google account";
                try {
                    String info = get("https://openidconnect.googleapis.com/v1/userinfo");
                    if (json(info, "email") != null) email = json(info, "email");
                } catch (IOException ignored) { }
                Settings.set("google.refresh", refresh);
                Settings.set("google.email", email);
                fileId = null;
            } catch (TimeoutException e) {
                throw new IOException("timed out waiting for the browser");
            } finally {
                srv.stop(0);
            }
        }

        /** On startup: pull your list from Drive if it's newer than the one on this computer. */
        static void startupSync() { if (signedIn()) syncNow(); }

        static void syncNow()
        {
            if (!signedIn()) return;
            String localText = Owned.serialize();
            long localTime = Owned.updated;
            IO.execute(() -> {
                try {
                    syncState = "syncing...";
                    notifyUi();
                    String id = findFile();
                    if (id != null) {
                        String remote = new String(getBytes(FILES + "/" + id + "?alt=media"), StandardCharsets.UTF_8);
                        long rt = Owned.updatedOf(remote);
                        if (rt > localTime) {
                            SwingUtilities.invokeAndWait(() -> Owned.apply(remote, true));
                            syncState = "loaded your brawlers from Google Drive";
                        } else if (rt < localTime) {
                            upload(localText);
                            syncState = "saved to Google Drive";
                        } else {
                            syncState = "in sync with Google Drive";
                        }
                    } else {
                        upload(localText);
                        syncState = "saved to Google Drive";
                    }
                    lastError = null;
                } catch (Exception e) {
                    syncState = "sync failed (" + e.getMessage() + ") - saved on this computer";
                }
                notifyUi();
            });
        }

        /** Debounced upload after you edit My Brawlers. */
        static void pushLater(String text)
        {
            if (!signedIn()) return;
            long gen = PUSH_GEN.incrementAndGet();
            IO.execute(() -> {
                try {
                    Thread.sleep(1500);
                    if (PUSH_GEN.get() != gen) return;      // a newer edit will upload instead
                    upload(text);
                    syncState = "saved to Google Drive";
                } catch (Exception e) {
                    syncState = "upload failed (" + e.getMessage() + ") - saved on this computer";
                }
                notifyUi();
            });
        }

        private static void notifyUi()
        {
            SwingUtilities.invokeLater(() -> { if (APP != null) { APP.onSyncStatus(); APP.repaint(); } });
        }

        // ------------------------------------------------------------ Drive calls

        private static String findFile() throws IOException
        {
            if (fileId != null) return fileId;
            String q = URLEncoder.encode("name='" + FILE_NAME + "'", StandardCharsets.UTF_8);
            String body = get(FILES + "?spaces=appDataFolder&fields=files(id)&q=" + q);
            return fileId = json(body, "id");
        }

        private static void upload(String text) throws IOException
        {
            String id = findFile();
            if (id != null) {
                send("PATCH", UPLOAD + "/" + id + "?uploadType=media", "text/plain; charset=UTF-8",
                     text.getBytes(StandardCharsets.UTF_8));
                return;
            }
            String b = "bdh" + random(12);
            String body = "--" + b + "\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n"
                + "{\"name\":\"" + FILE_NAME + "\",\"parents\":[\"appDataFolder\"]}\r\n"
                + "--" + b + "\r\nContent-Type: text/plain; charset=UTF-8\r\n\r\n" + text + "\r\n--" + b + "--\r\n";
            String res = send("POST", UPLOAD + "?uploadType=multipart&fields=id", "multipart/related; boundary=" + b,
                              body.getBytes(StandardCharsets.UTF_8));
            fileId = json(res, "id");
        }

        // ------------------------------------------------------------ HTTP + tokens

        private static String token() throws IOException
        {
            if (access != null && System.currentTimeMillis() < accessExp - 60_000) return access;
            try {
                takeToken(post(TOKEN, form("client_id", Settings.get("google.clientId", ""),
                    "client_secret", Settings.get("google.clientSecret", ""),
                    "refresh_token", Settings.get("google.refresh", ""), "grant_type", "refresh_token")));
            } catch (IOException e) {
                if (String.valueOf(e.getMessage()).contains("invalid_grant")) {
                    signOut();
                    lastError = "Google sign-in expired - please sign in again.";
                }
                throw e;
            }
            return access;
        }

        private static void takeToken(String body) throws IOException
        {
            String a = json(body, "access_token");
            if (a == null) throw new IOException("no access token");
            access = a;
            String exp = jsonNum(body, "expires_in");
            accessExp = System.currentTimeMillis() + 1000L * (exp == null ? 3000 : Long.parseLong(exp));
        }

        private static String get(String url) throws IOException
        {
            return new String(getBytes(url), StandardCharsets.UTF_8);
        }

        private static byte[] getBytes(String url) throws IOException
        {
            HttpRequest r = HttpRequest.newBuilder(URI.create(url)).timeout(Duration.ofSeconds(20))
                .header("Authorization", "Bearer " + token()).GET().build();
            return exec(r);
        }

        private static String send(String method, String url, String type, byte[] body) throws IOException
        {
            HttpRequest r = HttpRequest.newBuilder(URI.create(url)).timeout(Duration.ofSeconds(20))
                .header("Authorization", "Bearer " + token()).header("Content-Type", type)
                .method(method, HttpRequest.BodyPublishers.ofByteArray(body)).build();
            return new String(exec(r), StandardCharsets.UTF_8);
        }

        private static String post(String url, String form) throws IOException
        {
            HttpRequest r = HttpRequest.newBuilder(URI.create(url)).timeout(Duration.ofSeconds(20))
                .header("Content-Type", "application/x-www-form-urlencoded")
                .POST(HttpRequest.BodyPublishers.ofString(form)).build();
            return new String(exec(r), StandardCharsets.UTF_8);
        }

        private static byte[] exec(HttpRequest r) throws IOException
        {
            try {
                HttpResponse<byte[]> res = HTTP.send(r, HttpResponse.BodyHandlers.ofByteArray());
                if (res.statusCode() / 100 != 2) {
                    String b = new String(res.body(), StandardCharsets.UTF_8);
                    String err = json(b, "error_description");
                    if (err == null) err = json(b, "error");
                    if (err == null) err = json(b, "message");
                    throw new IOException("HTTP " + res.statusCode() + (err == null ? "" : ": " + err));
                }
                return res.body();
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                throw new IOException("interrupted");
            }
        }

        private static String form(String... kv)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i + 1 < kv.length; i += 2) {
                if (kv[i + 1] == null || kv[i + 1].isEmpty()) continue;
                if (sb.length() > 0) sb.append('&');
                sb.append(URLEncoder.encode(kv[i], StandardCharsets.UTF_8)).append('=')
                  .append(URLEncoder.encode(kv[i + 1], StandardCharsets.UTF_8));
            }
            return sb.toString();
        }

        private static Map<String, String> query(String raw)
        {
            Map<String, String> m = new HashMap<>();
            if (raw == null) return m;
            for (String p : raw.split("&")) {
                int eq = p.indexOf('=');
                if (eq > 0) m.put(URLDecoder.decode(p.substring(0, eq), StandardCharsets.UTF_8),
                                  URLDecoder.decode(p.substring(eq + 1), StandardCharsets.UTF_8));
            }
            return m;
        }

        private static String json(String body, String key)
        {
            Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"").matcher(body);
            return m.find() ? FaceLoader.unescape(m.group(1)) : null;
        }

        private static String jsonNum(String body, String key)
        {
            Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*(\\d+)").matcher(body);
            return m.find() ? m.group(1) : null;
        }

        private static String random(int bytes)
        {
            byte[] b = new byte[bytes];
            new SecureRandom().nextBytes(b);
            return Base64.getUrlEncoder().withoutPadding().encodeToString(b);
        }
    }

    // ===================================================================
    //  BUILT-IN DATA. The same format as the data file you can edit or
    //  download from Menu > Update Data (your file replaces this one).
    // ===================================================================

    static final String DEFAULT_DATA = """
# =====================================================================
#  Brawl Draft Helper data file
#  Edit this each season (Menu > Update Data > Open my data file), or host
#  it online (e.g. a GitHub Gist "raw" link) and use "Download & use".
#  Lines starting with # are ignored. Names are not case sensitive and
#  ignore spaces/punctuation ("Mr. P" = "mrp").
#
#  version  <text>
#  brawlers <Rarity> | <Class> | Name, Name, ...
#  alias    short, names = Real Name          (extra things you can type)
#  group    name = Brawler, Brawler, ...      (use as @name in counter lines)
#  counter  A, B, @group > X, Y, @group       (left side beats right side)
#  mode     Mode | good classes | strong picks
#  tier     S|A|B|C|D | names                 (current meta)
#  free     names                             (free to pick this season)
#  bush     names                             (bush control specialists)
#  map      Mode | Map | traits (open, walls, bushes) | ranked | best: names
#
#  New brawlers are added automatically from the official list (Brawlify)
#  when you're online, with their real class and rarity.
# =====================================================================
version 2026-12-08 (Nov 2026 update + Sept 2026 win rates)

# ---------------------------------------------------------- brawlers
# Official classes and rarities from Brawlify (Dec 2026) + the November 2026
# update (Thunder Frogs, Rey, Ruby). Newer brawlers are added automatically.
brawlers Starting        | Damage Dealer | Shelly
brawlers Rare            | Artillery     | Barley
brawlers Rare            | Damage Dealer | Colt, Nita
brawlers Rare            | Marksman      | Brock
brawlers Rare            | Support       | Poco
brawlers Rare            | Tank          | Bull, El Primo, Rosa
brawlers Super Rare      | Artillery     | Dynamike, Tick
brawlers Super Rare      | Controller    | Jessie, Penny
brawlers Super Rare      | Damage Dealer | 8-Bit, Carl, Rico
brawlers Super Rare      | Support       | Gus
brawlers Super Rare      | Tank          | Darryl, Jacky
brawlers Epic            | Artillery     | Grom, Larry & Lawrie
brawlers Epic            | Assassin      | Edgar, Sam, Shade, Stu
brawlers Epic            | Controller    | Bo, Emz, Gale, Griff, Meeple
brawlers Epic            | Damage Dealer | Colette, Lola, Pearl
brawlers Epic            | Marksman      | Angelo, Bea, Belle, Bonnie, Maisie, Mandy, Nani, Piper
brawlers Epic            | Support       | Berry, Pam
brawlers Epic            | Tank          | Ash, Bibi, Bolt, Frank, Hank, Trunk
brawlers Mythic          | Artillery     | Juju, Sprout
brawlers Mythic          | Assassin      | Alli, Buzz, Fang, Gigi, Lily, Melodie, Mico, Mortis, Starr Nova
brawlers Mythic          | Controller    | Charlie, Chuck, Cosmo, Finx, Gene, Lou, Mr. P, Otis, Squeak, Willow, Ziggy
brawlers Mythic          | Damage Dealer | Clancy, Eve, Lumi, Mina, Moe, Najia, R-T, Ruby, Tara, Vince
brawlers Mythic          | Marksman      | Janet, Rey
brawlers Mythic          | Support       | Byron, Doug, Glowy, Gray, Jae-Yong, Max, Ruffs, Wendy
brawlers Mythic          | Tank          | Buster, Damian, Ollie
brawlers Legendary       | Artillery     | Thunder Frogs
brawlers Legendary       | Assassin      | Cordelius, Crow, Kenji, Leon, Nori
brawlers Legendary       | Controller    | Amber, Sandy
brawlers Legendary       | Damage Dealer | Chester, Spike, Surge
brawlers Legendary       | Marksman      | Pierce
brawlers Legendary       | Support       | Kit
brawlers Legendary       | Tank          | Draco, Meg
brawlers Ultra Legendary | Assassin      | Kaze
brawlers Ultra Legendary | Controller    | Sirius

alias lnl, larry, lawrie = Larry & Lawrie
alias primo, ep = El Primo
alias 8bit, bit = 8-Bit
alias rt = R-T
alias mrp = Mr. P
alias jae, jy = Jae-Yong
alias tf, frogs, thunder = Thunder Frogs
alias nova, starr = Starr Nova

# ---------------------------------------------------------- counters
group throwers = Barley, Dynamike, Tick, Sprout, Grom, Larry & Lawrie, Juju, Thunder Frogs
group snipers  = Piper, Brock, Belle, Mandy, Angelo, Bea, Nani, Janet, Bonnie, Maisie, Byron, Pierce, Rey
group divers   = Mortis, Edgar, Crow, Leon, Mico, Kenji, Fang, Buzz, Sam, Stu, Cordelius, Melodie, Lily, Shade, Kaze, Alli, Gigi, Starr Nova, Nori
group tanks    = Bull, El Primo, Rosa, Darryl, Frank, Bibi, Jacky, Ash, Hank, Buster, Meg, Draco, Trunk, Damian, Ollie
group antitank = Shelly, Colette, Spike, Emz, Surge, Lou
group antidive = Gale, Otis, Gene, Charlie, Emz, Shelly, Buster, Bull, Jacky
group healers  = Byron, Poco, Pam, Berry, Gene, Doug, Kit, Max, Gus, Jae-Yong, Wendy, Glowy

counter @divers > @throwers, @snipers
counter @snipers > @throwers
counter @antitank > @tanks
counter @antidive > @divers
counter @throwers > Bull, El Primo, Rosa, Jacky, Frank, Ash, Darryl, Hank, Doug
counter Buster > Piper, Belle, Mandy, Angelo, Brock, Bea, Janet, Rico, Colt, Nani, Pierce, Rey
counter Kit > Piper, Belle, Mandy, Angelo, Byron, Brock, Barley
counter Crow > @healers
counter Bea, Colette > Frank, Hank, Rosa, Meg
counter Squeak, Sandy, Amber > Bull, El Primo, Rosa, Darryl, Jacky

# ---------------------------------------------------------- modes
# Strong picks: the top win rates per mode (brawltime.ninja via Timesaver, Sept 2026)
# first, then long-standing mode specialists.
mode Gem Grab   | Controller, Support, Damage Dealer | Ollie, Eve, Juju, Bolt, R-T, Larry & Lawrie, Jae-Yong, Sam, Gene, Tara, Max, Sandy, Byron, Lou, Otis, Gray, Doug, Penny, Amber, Kit
mode Brawl Ball | Tank, Assassin, Damage Dealer      | Bolt, Wendy, Juju, Jae-Yong, R-T, Eve, Ollie, Rosa, Bibi, Frank, Mortis, Max, Fang, Gale, Shelly, El Primo, Bull, Buzz, Doug, Draco, Kenji, Moe, Edgar, Meg, Kaze
mode Heist      | Damage Dealer, Artillery, Assassin | Sam, Rosa, Hank, Clancy, Doug, Gigi, Wendy, Shade, 8-Bit, Colt, Bull, Brock, Darryl, Nita, Barley, Dynamike, Rico, Jessie, Colette, Spike, Lola, Pearl, Edgar
mode Bounty     | Marksman, Controller               | Ollie, Bolt, Rosa, Buster, Sam, Eve, Piper, Belle, Mandy, Angelo, Brock, Bea, Nani, Byron, Janet, Bonnie, Maisie, Tick, Pierce
mode Hot Zone   | Controller, Tank, Artillery, Damage Dealer | Cosmo, Rosa, Eve, Sam, Bolt, Draco, Emz, Sandy, Sprout, Barley, Tick, Lou, Squeak, Spike, Jessie, Penny, Bo, Otis, Charlie, Gale, Chuck, Doug, Juju
mode Knockout   | Marksman, Artillery, Controller    | Cosmo, Rosa, Clancy, Jacky, Sam, Draco, Wendy, Hank, Bolt, Doug, Piper, Belle, Mandy, Angelo, Byron, Janet, Tick, Dynamike, Grom, Bonnie, Maisie, Sprout, Willow, Larry & Lawrie, Nani

# ---------------------------------------------------------- meta
# From competitive win rates across all modes (brawltime.ninja via Timesaver,
# Sept 28 2026), adjusted for the Nov 2026 balance patch (buffs: Draco, Hank,
# Melodie, Chuck, Darryl, Ziggy, Shelly; nerfs: Wendy, Max, Amber, Shade, Gus,
# Pierce, Maisie, Nori). Unrated brawlers count as neutral. Update each season.
tier S | Bolt, Cosmo, Ollie, Eve, Rosa, Sam, Juju, Draco
tier A | Wendy, Jae-Yong, R-T, Clancy, Hank, Larry & Lawrie, Doug, Gigi, Buster, Jacky
tier B | Melodie, Chuck, Darryl, Ziggy, Bibi, Bo, Brock, Belle, Shade, 8-Bit, Max, Amber
bush Tara, Bo, Rosa, Leon, Sandy

# Ranked (Nov 2026): every brawler must be Power 11, and each season you get
# 6 free maxed brawlers. Mark YOUR 6 in My Brawlers ("SEASON"). If the free
# ones are the same for everybody, you can list them here instead:
# free Name, Name, ...

# ---------------------------------------------------------- maps
# "ranked" = in the current competitive pool (Timesaver, Sept 2026; pools rotate
# every few weeks - check the Events screen). "best:" = top picks on that map.
map Gem Grab   | Hard Rock Mine     | walls, bushes | ranked | best: Ollie, Eve, Hank, Sam, Bibi, Bo
map Gem Grab   | Undermine          | walls | ranked
map Gem Grab   | Let Me Dance       | ranked
map Gem Grab   | Sapphire Plains    | ranked
map Gem Grab   | Crystal Arcade     | walls | ranked
map Gem Grab   | Double Swoosh      | walls
map Gem Grab   | Gem Fort           | walls, bushes
map Gem Grab   | Open Space         | open
map Gem Grab   | Deathcap Trap
map Gem Grab   | Rustic Arcade

map Brawl Ball | Sneaky Fields      | bushes | ranked | best: Bolt, Wendy, Juju
map Brawl Ball | Center Stage       | walls | ranked
map Brawl Ball | Pinball Dreams     | walls | ranked
map Brawl Ball | Triple Dribble     | bushes | ranked
map Brawl Ball | Super Beach        | open | ranked | best: Bolt, Wendy, Juju
map Brawl Ball | Backyard Bowl      | walls
map Brawl Ball | Beach Ball         | open
map Brawl Ball | Pinhole Punt
map Brawl Ball | Sunny Soccer

map Heist      | Bridge Too Far     | walls | ranked | best: Wendy, Shade, 8-Bit, Sam, Rosa
map Heist      | Kaboom Canyon      | walls | ranked
map Heist      | Hot Potato         | walls | ranked
map Heist      | Safe Zone          | open | ranked
map Heist      | Pit Stop           | ranked
map Heist      | Plain Text

map Bounty     | Shooting Star      | open | ranked | best: Ollie, Bolt, Buster
map Bounty     | Snake Prairie      | bushes | ranked
map Bounty     | Canal Grande       | ranked
map Bounty     | Hideout            | walls, bushes | ranked
map Bounty     | Layer Cake         | walls | ranked
map Bounty     | Dry Season         | open

map Hot Zone   | Ring Of Fire       | open | ranked
map Hot Zone   | Parallel Plays     | walls | ranked
map Hot Zone   | Dueling Beetles    | walls, bushes | ranked
map Hot Zone   | Open Zone          | open | ranked
map Hot Zone   | Bejeweled          | ranked
map Hot Zone   | Open Business      | open

map Knockout   | Belles Rock        | walls | ranked | best: Doug, Bolt, Brock
map Knockout   | Goldarm Gulch      | walls | ranked
map Knockout   | Out In The Open    | open | ranked
map Knockout   | New Horizons       | open | ranked
map Knockout   | Flaring Phoenix    | walls, bushes | ranked
map Knockout   | New Perspective
map Knockout   | Deep End
""";
}
