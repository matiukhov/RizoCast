using System;
using Gst;

namespace RizoCast.MediaCore.Receiver.Ingest;

/// <summary>
/// Boilerplate-reducing facade over <see cref="GLib.Object.SetProperty(string, GLib.Value)"/> for
/// the GLib property types the Receiver pipeline configures (bool/int/uint/ulong/string/enum/caps).
/// Duplicated from Source's <c>GstElementExtensions</c> to keep MediaCore.Receiver free of a
/// cross-module reference into MediaCore.Source. gstreamer-sharp (ADR-0022) exposes no
/// <see cref="Element"/> indexer, so SetProperty is the surface.
/// </summary>
internal static class GstElementExtensions
{
    public static void Prop(this Element el, string name, bool value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, int value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, uint value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, ulong value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, string value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    /// <summary>
    /// Generic enum/struct fallback — boxes through the <see cref="object"/> ctor, which GLib
    /// routes by runtime type. For enum-valued int properties (e.g. <c>mp4mux.fragment-mode</c>).
    /// </summary>
    public static void PropObj(this Element el, string name, object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    /// <summary>
    /// <see cref="Gst.Caps"/> overload (e.g. <c>capsfilter.caps</c>) — boxed via the
    /// <see cref="GLib.Value"/> GType-name ctor, the canonical gstreamer-sharp way to box GstCaps.
    /// </summary>
    public static void Prop(this Element el, string name, Caps value)
    {
        // "GstCaps" is the registered GType for Gst.Caps in the bindings — do not localise.
        using var v = new GLib.Value(value, "GstCaps");
        el.SetProperty(name, v);
    }
}
