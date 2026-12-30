using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace VRPerformanceLogger
{
    /// <summary>The list of what "custom" collects: a tick per item, and one per category that ticks all of its items.</summary>
    internal sealed class CollectDialog : Form
    {
        /// <summary>Windows' tree loses count of a quick second click on a box: it is taken as nothing.</summary>
        sealed class TickTree : TreeView
        {
            protected override void WndProc(ref Message m) { if (m.Msg != 0x203) base.WndProc(ref m); }   // WM_LBUTTONDBLCLK
        }

        readonly Theme T;
        readonly TickTree tree = new TickTree();
        bool changing;

        public CollectDialog(Theme theme, IEnumerable<string> items, Icon icon)
        {
            T = theme;
            var on = new HashSet<string>(items);
            Text = Texts.T("app.collect");
            Font = T.Body;
            BackColor = T.Bg;
            ForeColor = T.Text;
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            if (icon != null) Icon = icon;
            float s = DeviceDpi / 96f;
            Func<int, int> d = px => (int)Math.Round(px * s);
            ClientSize = new Size(d(460), d(560));
            MinimumSize = new Size(d(360), d(360));

            tree.CheckBoxes = true;
            tree.Dock = DockStyle.Fill;
            tree.BorderStyle = BorderStyle.None;
            tree.BackColor = T.Card;
            tree.ForeColor = T.Text;
            tree.ShowLines = false;
            tree.ItemHeight = d(26);
            tree.AccessibleName = Text;
            foreach (var g in Measures.Items.GroupBy(i => i.Group))
            {
                var node = new TreeNode();
                foreach (var i in g) node.Nodes.Add(new TreeNode(NameOf(i)) { Tag = i.Id, Checked = on.Contains(i.Id) });
                node.Tag = null;
                node.Name = g.Key;
                tree.Nodes.Add(node);
                Count(node);
            }
            tree.AfterCheck += OnCheck;

            var ok = new FlatButton(T) { Text = "OK", Primary = true, Surface = T.Bg };
            var cancel = new FlatButton(T) { Text = Texts.T("app.cancel"), Surface = T.Bg };
            ok.Click += (o, e) => DialogResult = DialogResult.OK;
            cancel.Click += (o, e) => DialogResult = DialogResult.Cancel;
            KeyPreview = true;
            KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel; };
            ok.Size = ok.Measure();
            cancel.Size = cancel.Measure();
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = d(54), Padding = new Padding(d(8)), BackColor = T.Bg };
            bar.Controls.Add(ok);
            bar.Controls.Add(cancel);
            var box = new Panel { Dock = DockStyle.Fill, Padding = new Padding(d(10)), BackColor = T.Card };
            box.Controls.Add(tree);
            Controls.Add(box);
            Controls.Add(bar);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            T.StyleTitleBar(Handle);
            T.StyleNative(tree, "DarkMode_Explorer");
        }

        static string NameOf(Measures.Item i)
        {
            return Texts.T(i.Group == "files" || i.Id == "vrserver_cpu" ? "app.collect." + i.Id : "viewer.series." + i.Id);
        }

        void OnCheck(object sender, TreeViewEventArgs e)
        {
            if (changing) return;
            changing = true;
            if (e.Node.Parent == null) foreach (TreeNode n in e.Node.Nodes) n.Checked = e.Node.Checked;
            changing = false;
            Count(e.Node.Parent ?? e.Node);
        }

        /// <summary>A category is ticked when all of its items are, and tells how many.</summary>
        void Count(TreeNode group)
        {
            int n = group.Nodes.Cast<TreeNode>().Count(x => x.Checked);
            changing = true;
            group.Checked = n == group.Nodes.Count;
            changing = false;
            group.Text = Texts.T(group.Name == "files" ? "app.collect.files" : "viewer.group." + group.Name) + "  (" + n + "/" + group.Nodes.Count + ")";
        }

        public string[] Chosen
        {
            get { return tree.Nodes.Cast<TreeNode>().SelectMany(g => g.Nodes.Cast<TreeNode>()).Where(x => x.Checked).Select(x => (string)x.Tag).ToArray(); }
        }
    }
}
