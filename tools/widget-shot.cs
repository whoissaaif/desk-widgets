// Writes a community widget's preview.png without running the app.
//
// It compiles widget.cs the way the app does when it installs one (Plugins.Compile in
// src\Plugins.cs: the C# compiler that ships with Windows, the same references, against a built
// DeskWidgets.exe), creates the widget with fresh settings, and saves what WidgetWindow.Snapshot
// draws - the same bitmap the library shows on a card and "Save Preview" writes. At Dpi 1 a small
// widget comes out 170 x 170, a medium 364 x 170 and a large 364 x 382, which is what the
// previews in widgets\ already are.
//
// Nothing is shown on screen and no message loop runs, so a widget draws in the same preview mode
// it uses for a library card (IsHandleCreated is false) and its sample values are what you see.
//
// Built and driven by tools\make-previews.ps1:
//   widget-shot.exe <widget.cs> <out.png> [face]        face: dark (default), light or vibrant
using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CSharp;
using DeskWidgets;

static class WidgetShot
{
    const int MaxBytes = 105000;   // the gallery's limit for preview.png (tools\widget-rules.mjs)

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: widget-shot <widget.cs> <out.png> [dark|light|vibrant]");
            return 2;
        }
        string sourcePath = args[0], outPath = args[1], face = args.Length > 2 ? args[2] : "dark";
        string size = args.Length > 3 ? args[3] : null;          // optional WxH, to check a resized card
        try
        {
            Assembly widget;
            string error = Compile(sourcePath, out widget);
            if (error != null)
            {
                Console.WriteLine("does not compile:");
                Console.WriteLine(error);
                return 1;
            }

            Type cls = widget.GetTypes().FirstOrDefault(t => t.GetCustomAttributes(typeof(DeskWidgetAttribute), false).Length == 1);
            if (cls == null) { Console.WriteLine("no class marked [DeskWidget]"); return 1; }

            var settings = new Section("new");
            settings.Set("face", face);
            if (size != null)
            {
                string[] wh = size.Split('x');
                settings.Set("custom_w", wh[0]);
                settings.Set("custom_h", wh[1]);
            }

            using (var instance = (WidgetWindow)Activator.CreateInstance(cls, new object[] { settings }))
            {
                MethodInfo snapshot = typeof(WidgetWindow).GetMethod("Snapshot", BindingFlags.Instance | BindingFlags.NonPublic);
                using (var shot = (Bitmap)snapshot.Invoke(instance, null))
                    Save(shot, outPath);
                Console.WriteLine("ok      " + Path.GetFileName(outPath) + "  " + cls.Name);
            }
            return 0;
        }
        catch (TargetInvocationException e)
        {
            Console.WriteLine("threw: " + (e.InnerException ?? e).Message);
            return 1;
        }
        catch (Exception e)
        {
            Console.WriteLine("failed: " + e.Message);
            return 1;
        }
    }

    // The references and options src\Plugins.cs gives a widget, and nothing else.
    static string Compile(string sourcePath, out Assembly assembly)
    {
        assembly = null;
        string host = typeof(WidgetWindow).Assembly.Location;
        string output = Path.Combine(Path.GetTempPath(), "widget-shot-" + Guid.NewGuid().ToString("N") + ".dll");
        var options = new CompilerParameters
        {
            GenerateExecutable = false, GenerateInMemory = false, IncludeDebugInformation = false,
            OutputAssembly = output, CompilerOptions = "/optimize+ /codepage:65001"
        };
        options.ReferencedAssemblies.AddRange(new[]
        {
            "System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll",
            "System.Xml.dll", "System.Xml.Linq.dll", "System.Web.Extensions.dll", "System.Security.dll", host
        });
        try
        {
            using (var csc = new CSharpCodeProvider(new Dictionary<string, string> { { "CompilerVersion", "v4.0" } }))
            {
                CompilerResults result = csc.CompileAssemblyFromFile(options, sourcePath);
                var errors = result.Errors.Cast<CompilerError>().Where(e => !e.IsWarning).ToList();
                if (errors.Count > 0)
                    return string.Join(Environment.NewLine, errors.Take(6).Select(e => "  line " + e.Line + ": " + e.ErrorText));
            }
            // Loaded from bytes, so nothing keeps a lock on the file.
            assembly = Assembly.Load(File.ReadAllBytes(output));
            return null;
        }
        finally
        {
            try { if (File.Exists(output)) File.Delete(output); }
            catch (IOException) { }
        }
    }

    // Native size when it fits the gallery's limit, halved until it does.
    static void Save(Bitmap shot, string outPath)
    {
        for (float scale = 1f; scale >= 0.25f; scale /= 2)
        {
            int w = Math.Max(1, (int)(shot.Width * scale)), h = Math.Max(1, (int)(shot.Height * scale));
            using (var small = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            using (var ms = new MemoryStream())
            {
                small.SetResolution(96, 96);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(shot, 0, 0, w, h);
                }
                small.Save(ms, ImageFormat.Png);
                if (ms.Length <= MaxBytes || scale <= 0.25f)
                {
                    File.WriteAllBytes(outPath, ms.ToArray());
                    return;
                }
            }
        }
    }
}
