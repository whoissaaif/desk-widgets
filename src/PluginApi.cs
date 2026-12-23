using System;
using System.Collections.Generic;
using System.Drawing;

namespace DeskWidgets
{
    // What community widgets compile against ("API v4"): this file plus WidgetWindow, CardWidget,
    // Section, PopupMenu, InputDialog, Http, CalEvent, Ics, MediaSession, F1, F1LiveFeed.
    // Treat public signatures as frozen: changing one breaks every installed widget.
    public static class PluginApi
    {
        // Bump this whenever anything is ADDED to that surface, not only when something changes.
        // A widget declares the version it needs, and Community.Confirm refuses to install one that
        // needs more than this app has, with a message telling the person to update. Adding
        // MediaSession.Seek without bumping is why installing Now Playing v2 on an older app showed
        // a raw compiler error instead: the widget asked for 2, the older app also said 2, and the
        // check saw nothing wrong.
        public const int Version = 4;

        public static string DataDir { get { return App.DataDir; } }

        // Puts a widget on the desktop, centred on 'center' in screen coordinates, exactly as
        // dragging one out of the library does: it gets its own settings section, is saved, and is
        // removed like any other. 'typeId' is a registered type's id — a widget passes its own
        // (Settings.Type) to hand a copy of itself to the desktop. 'seed' writes the new widget's
        // settings before it is built, which is how a note peeled off a pad carries its text.
        // 'followCursor' leaves the new widget under the pointer until the mouse is let go, so a
        // peel can be one unbroken movement; pass false when the gesture has already finished.
        // Does nothing if the id names no installed widget. Returns at once: the drag, if any,
        // runs after the calling mouse handler.
        public static void AddWidget(string typeId, Point center, bool followCursor, Action<Section> seed)
        {
            if (App.Current == null || string.IsNullOrEmpty(typeId)) return;
            WidgetType type = WidgetRegistry.Find(typeId);
            if (type == null) return;
            App.Current.AddWidget(type, center, followCursor, seed);
        }

        // Takes a widget off the desktop, with its settings, asking nothing: a widget passes itself
        // to remove itself at the end of its own animation. Nothing is asked because the person's
        // action was the answer, so ask first wherever that isn't plain.
        public static void RemoveWidget(WidgetWindow w)
        {
            if (App.Current != null) App.Current.RemoveWidgetNow(w);
        }

        public static string Protect(string plain) { return Secrets.Protect(plain); }
        public static string Unprotect(string stored) { return Secrets.Unprotect(stored); }

        public static event Action CalendarChanged
        {
            add { if (App.Current != null) App.Current.CalendarEventsChanged += value; }
            remove { if (App.Current != null) App.Current.CalendarEventsChanged -= value; }
        }

        public static List<CalEvent> CalendarEvents
        {
            get { return App.Current != null ? App.Current.CalendarEvents : new List<CalEvent>(); }
        }

        public static bool HasCalendar
        {
            get { return App.Current != null && App.Current.HasCalendar; }
        }

        public static void PublishCalendar(WidgetWindow source, List<CalEvent> events)
        {
            if (App.Current != null) App.Current.PublishCalendar(source, events);
        }
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class DeskWidgetAttribute : Attribute
    {
        public string Name, Description;
    }
}
