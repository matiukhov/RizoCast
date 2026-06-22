using Gst;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Identical to <c>RizoCast.MediaCore.Source.Pipeline.GstElementExtensions</c> in the
/// production code, copy-pasted because the test project doesn't reference MediaCore.Source
/// (black-box rule). Both files must stay in lockstep — if a new overload lands in the
/// production extension, mirror it here. Keep the list minimal to keep that easy: only the
/// types the test probe actually sets.
/// </summary>
internal static class GstPropExtensions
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

    public static void Prop(this Element el, string name, string value)
    {
        using var v = new GLib.Value(value);
        el.SetProperty(name, v);
    }

    public static void Prop(this Element el, string name, Caps value)
    {
        // "GstCaps" is the registered GType name for Gst.Caps — fixed by gstreamer-sharp
        // bindings; do not localise.
        using var v = new GLib.Value(value, "GstCaps");
        el.SetProperty(name, v);
    }
}
