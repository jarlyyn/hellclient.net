using Python.Runtime;

namespace Hellclient.PythonEngine.Infras.Components.PyUserinput;

internal static class PyObjectExtensions
{
    public static void SetOwnedAttr(this PyObject target, string name, PyObject value)
    {
        using (value) target.SetAttr(name, value);
    }
}
