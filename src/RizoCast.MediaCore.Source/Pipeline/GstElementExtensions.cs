using System;
using Gst;

namespace RizoCast.MediaCore.Source.Pipeline;

/// <summary>
/// Thin wrapper around <see cref="GLib.Object.SetProperty"/> handling the <see cref="GLib.Value"/>
/// boxing for the property types the pipeline configures (bool / int / double / string / enum). Keeps
/// call sites readable — <c>el.Prop("is-live", true)</c> beats the four-line GLib.Value dance on a hot
/// path hit dozens of times during pipeline assembly. The in-repo gstreamer-sharp fork
/// (<see href="../../../docs/adr/0022-gstreamer-sharp-in-repo-fork.md">ADR-0022</see>) exposes no
/// <see cref="Element"/> indexer, only <see cref="GLib.Object.SetProperty(string, GLib.Value)"/>.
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

    public static void Prop(this Element el, string name, double value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, string value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    /// <summary>Generic typed object setter — for non-primitive property types (e.g. a GObject-typed property).</summary>
    public static void Prop(this Element el, string name, GLib.Object value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    /// <summary>
    /// Dedicated Caps overload: <see cref="Gst.Caps"/> derives from <see cref="GLib.Opaque"/> (not
    /// <see cref="GLib.Object"/>), so the GLib.Value boxing needs the typename, not just the instance.
    /// </summary>
    public static void Prop(this Element el, string name, Caps value)
    {
        // "GstCaps" is the registered GType name for Gst.Caps — fixed by the bindings; do not localise.
        using var v = new GLib.Value(value, "GstCaps");
        el.SetProperty(name, v);
    }

    /// <summary>
    /// Generic enum/struct fallback. Boxes through the <c>System.Object</c> ctor, which the GLib
    /// bindings route by the object's runtime type. Used for int-with-enum-meaning properties (e.g.
    /// <c>videotestsrc.pattern</c>).
    /// </summary>
    public static void PropObj(this Element el, string name, object value)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    /// <summary>
    /// String-deserialising property setter via <see cref="Gst.Util.SetObjectArg"/>, for complex
    /// GValue shapes the .NET binding cannot box directly — canonically <c>audiomixmatrix.matrix</c>
    /// (a nested <c>GValueArray</c> of <c>double</c> that crashes the bindings' copy path; the string
    /// form parses cleanly). Equivalent to <c>gst-launch &lt;element&gt; &lt;name&gt;=&lt;value&gt;</c>.
    /// </summary>
    public static void PropString(this Element el, string name, string value)
    {
        Gst.Util.SetObjectArg(el, name, value);
    }
}
