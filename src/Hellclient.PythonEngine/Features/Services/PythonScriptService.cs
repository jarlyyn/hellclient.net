
using Hellclient.PythonEngine.Features.States;
using Hellclient.World.Types;
using Python.Runtime;
namespace Hellclient.PythonEngine.Features.Services;


public interface IPythonScriptService
{
    public void InstallTo(PythonEngineContext context);
    public void Open(PythonEngineContext context);
    public void Run(PythonEngineContext context, string script);
    public void Close(PythonEngineContext context);
    public void OnConnect(PythonEngineContext context);
    public void OnDisconnect(PythonEngineContext context);
    public void OnTrigger(PythonEngineContext context, Line line, Trigger trigger, MatchResult matchResult);
    public void OnAlias(PythonEngineContext context, string message, Alias alias, MatchResult matchResult);
    public void OnTimer(PythonEngineContext context, World.Types.Timer timer);
    public void OnCallback(PythonEngineContext context, Callback cb);
    public void OnBroadCast(PythonEngineContext context, Broadcast bc);
    public void OnHUDClick(PythonEngineContext context, Click c);
    public void OnResponse(PythonEngineContext context, Message msg);
    public void OnAssist(PythonEngineContext context, string script);
    public void OnFocus(PythonEngineContext context);
    public void OnLoseFocus(PythonEngineContext context);
    public void OnKeyUp(PythonEngineContext context, string key);
    public bool OnSubneg(PythonEngineContext context, byte code, byte[] data);
    public bool OnLine(PythonEngineContext context, string line, string ansi);
    public void OnAfterLine(PythonEngineContext context, string line, string ansi);
    public bool OnSend(PythonEngineContext context, string message);
}
public partial class PythonScriptService : IPythonScriptService
{
    public void InstallTo(PythonEngineContext context)
    {
        initPyAPI(context);
        initMetronome(context);
        initUserinput(context);
    }
    public void handleError(PythonEngineContext context, Exception ex)
    {
        context.World.HandleScriptError(ex);
        if (ex is PythonException pyEx)
        {
            context.World.DoPrintSystem($"[Script Error] {pyEx.Message}");
        }
    }
    public void Open(PythonEngineContext context)
    {
        var data = context.World.GetScriptData()!;
        context.Events.OnOpen = data.OnOpen;
        context.Events.OnClose = data.OnClose;
        context.Events.OnConnect = data.OnConnect;
        context.Events.OnDisconnect = data.OnDisconnect;
        context.Events.OnBroadcast = data.OnBroadcast;
        context.Events.OnResponse = data.OnResponse;
        context.Events.OnHUDClick = data.OnHUDClick;
        context.Events.OnBuffer = data.OnBuffer;
        context.Events.OnSubneg = data.OnSubneg;
        context.Events.OnBufferMax = data.OnBufferMax;
        context.Events.OnBufferMin = data.OnBufferMin;
        context.Events.OnFocus = data.OnFocus;
        context.Events.OnLoseFocus = data.OnLoseFocus;
        context.Events.OnKeyUp = data.OnKeyUp;
        context.Events.OnLine = data.OnLine;
        context.Events.OnAfterLine = data.OnAfterLine;
        context.Events.OnSend = data.OnSend;
        var entry = Path.Combine(context.World.GetPluginOptions().Location, "main.py");
        var entrydata = File.ReadAllText(entry);
        using (Python.Runtime.Py.GIL())
        {

            try
            {
                context.Scope.Exec(entrydata);
                if (data.OnOpen != "")
                {
                    callByName(context, data.OnOpen);
                }
            }
            catch (Exception ex)
            {
                handleError(context, ex);
            }
        }
    }
    private void callByName(PythonEngineContext context, string funcname, params object?[] args)
        => invokeByName(context, funcname, false, args);

    private bool callBooleanByName(PythonEngineContext context, string funcname, params object?[] args)
        => invokeByName(context, funcname, true, args);

    // Called with the GIL held. Existing PyObjects are borrowed; converted arguments are owned here.
    private bool invokeByName(PythonEngineContext context, string funcname, bool readBoolean, object?[] args)
    {
        var owned = new List<PyObject>();
        try
        {
            using var func = context.Scope.Eval(funcname);
            var pyArgs = new PyObject[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] is PyObject borrowed) pyArgs[i] = borrowed;
                else
                {
                    var value = args[i].ToPython();
                    owned.Add(value);
                    pyArgs[i] = value;
                }
            }
            using var result = func.Invoke(pyArgs);
            return readBoolean && result.IsTrue();
        }
        catch (Exception ex)
        {
            handleError(context, ex);
        }
        finally
        {
            foreach (var value in owned) value.Dispose();
        }
        return false;
    }
    public void Run(PythonEngineContext context, string script)
    {
        using (Python.Runtime.Py.GIL())
        {
            try
            {
                context.Scope.Exec(script);
            }
            catch (Exception ex)
            {
                handleError(context, ex);
            }
        }
    }
    public void Close(PythonEngineContext context)
    {
        using (Python.Runtime.Py.GIL())
        {

            if (context.Events.OnClose != "")
            {

                callByName(context, context.Events.OnClose);
            }
            context.Scope.Dispose();
            context.Global.Dispose();
        }

    }
    public void OnConnect(PythonEngineContext context)
    {
        if (context.Events.OnConnect != "")
        {
            using (Python.Runtime.Py.GIL())
            {

                callByName(context, context.Events.OnConnect);
            }
        }
    }
    public void OnDisconnect(PythonEngineContext context)
    {
        if (context.Events.OnDisconnect != "")
        {
            using (Python.Runtime.Py.GIL())
            {
                callByName(context, context.Events.OnDisconnect);
            }
        }
    }
    public void OnTrigger(PythonEngineContext context, Line line, Trigger trigger, MatchResult matchResult)
    {
        if (trigger.Script == "")
        {
            return;
        }
        using (Python.Runtime.Py.GIL())
        {
            using var model = new PyDict();
            foreach (var kv in matchResult.Named)
            {
                using var value = kv.Value.ToPython();
                model[kv.Key] = value;
            }
            for (var k = 0; k < matchResult.List.Count; k++)
            {
                switch (k)
                {
                    case 0:
                        using (var value = matchResult.List[k].ToPython()) model["10"] = value;
                        break;
                    case > 9:
                        break;

                }
                using var item = matchResult.List[k].ToPython();
                model[$"{(k - 1).ToString()}"] = item;
            }
            callByName(context, trigger.Script, trigger.Name, line.ToPlainText(), model);
        }
    }
    public void OnAlias(PythonEngineContext context, string message, Alias alias, MatchResult matchResult)
    {
        if (alias.Script == "")
        {
            return;
        }
        using (Python.Runtime.Py.GIL())
        {
            using var model = new PyDict();
            foreach (var kv in matchResult.Named)
            {
                using var value = kv.Value.ToPython();
                model[kv.Key] = value;
            }
            for (var k = 0; k < matchResult.List.Count; k++)
            {
                switch (k)
                {
                    case 0:
                        using (var value = matchResult.List[k].ToPython()) model["10"] = value;
                        break;
                    case > 9:
                        break;

                }
                using var item = matchResult.List[k].ToPython();
                model[$"{(k - 1).ToString()}"] = item;
            }
            callByName(context, alias.Script, alias.Name, message, model);
        }
    }
    public void OnTimer(PythonEngineContext context, World.Types.Timer timer)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, timer.Script, timer.Name);
        }
    }
    public void OnCallback(PythonEngineContext context, Callback cb)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, cb.Script, cb.Name, cb.ID, cb.Code, cb.Data);
        }
    }
    public void OnBroadCast(PythonEngineContext context, Broadcast bc)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, context.Events.OnBroadcast, bc.Message, bc.Global, bc.Channel, bc.ID);
        }
    }
    public void OnHUDClick(PythonEngineContext context, Click c)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, context.Events.OnHUDClick, c.X, c.Y);
        }
    }
    public void OnResponse(PythonEngineContext context, Message msg)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, context.Events.OnResponse, msg.Type, msg.ID, msg.Data);
        }
    }
    public void OnAssist(PythonEngineContext context, string script)
    {
        using (Python.Runtime.Py.GIL())
        {
            callByName(context, script);
        }
    }
    public void OnFocus(PythonEngineContext context)
    {
        if (context.Events.OnFocus != "")
        {
            using (Python.Runtime.Py.GIL())
            {
                callByName(context, context.Events.OnFocus);
            }
        }
    }
    public void OnLoseFocus(PythonEngineContext context)
    {
        if (context.Events.OnLoseFocus != "")
        {
            using (Python.Runtime.Py.GIL())
            {
                callByName(context, context.Events.OnLoseFocus);
            }
        }
    }
    public void OnKeyUp(PythonEngineContext context, string key)
    {
        if (context.Events.OnKeyUp != "")
        {
            using (Python.Runtime.Py.GIL())
            {
                callByName(context, context.Events.OnKeyUp, key);
            }
        }
    }
    public bool OnSubneg(PythonEngineContext context, byte code, byte[] data)
    {
        if (context.Events.OnSubneg == "")
        {
            return false;
        }
        using (Python.Runtime.Py.GIL())
        {
            return callBooleanByName(context, context.Events.OnSubneg, code, data);
        }
    }
    public bool OnLine(PythonEngineContext context, string line, string ansi)
    {
        if (context.Events.OnLine == "")
        {
            return false;
        }
        using (Python.Runtime.Py.GIL())
        {
            return callBooleanByName(context, context.Events.OnLine, line, ansi);
        }
    }
    public void OnAfterLine(PythonEngineContext context, string line, string ansi)
    {
        if (context.Events.OnAfterLine != "")
        {
            using (Python.Runtime.Py.GIL())
            {
                callByName(context, context.Events.OnAfterLine, line, ansi);
            }
        }
    }
    public bool OnSend(PythonEngineContext context, string message)
    {
        if (context.Events.OnSend == "")
        {
            return false;
        }
        using (Python.Runtime.Py.GIL())
        {
            return callBooleanByName(context, context.Events.OnSend, message);
        }
    }

}
