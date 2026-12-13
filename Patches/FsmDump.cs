using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HutongGames.PlayMaker;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Debug-only FSM dump: every PlayMaker FSM under the hero, with per-state actions (type +
/// key field values) and FSM variables, written to BepInEx/FlintTweaks-fsms.txt once per
/// session when [Debug] LogParticles is on. Unlike a plain transition dump, the action list
/// shows which animation / particle / audio actions a state actually runs (e.g. the
/// Flintstone states in Tool Attacks), so cast presentation can be traced from the log alone.
/// </summary>
internal static class FsmDumper
{
    private static ManualLogSource? _log;

    internal static void Init(ManualLogSource log) => _log = log;

    internal static bool Dump(HeroController hero)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# FSM dump - FlintTweaks (hero)");
            sb.AppendLine(
                $"# scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name} time={DateTime.Now:O}");

            foreach (PlayMakerFSM fsmComp in hero.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                DumpFsm(sb, fsmComp, hero.transform);
            }

            string path = Path.Combine(Paths.BepInExRootPath, "FlintTweaks-fsms.txt");
            File.WriteAllText(path, sb.ToString());
            _log?.LogInfo($"[Dbg] FSM dump written to {path}");
            return true;
        }
        catch (Exception e)
        {
            _log?.LogError($"[Dbg] FSM dump failed: {e}");
            return false;
        }
    }

    private static void DumpFsm(StringBuilder sb, PlayMakerFSM fsmComp, Transform heroRoot)
    {
        Fsm? fsm = fsmComp.Fsm;
        if (fsm == null)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"## {FullPathOf(fsmComp.transform, heroRoot)} (fsm name: {fsm.Name})");

        sb.AppendLine("### variables");
        try
        {
            object? vars = fsm.Variables;
            if (vars != null)
            {
                foreach (PropertyInfo prop in vars.GetType().GetProperties())
                {
                    if (!prop.Name.EndsWith("Variables") || prop.GetValue(vars) is not IEnumerable list)
                    {
                        continue;
                    }

                    foreach (object? variable in list)
                    {
                        if (variable == null)
                        {
                            continue;
                        }

                        string name = variable.GetType().GetProperty("Name")?.GetValue(variable)?.ToString() ?? "?";
                        object? value = variable.GetType().GetProperty("Value")?.GetValue(variable);
                        sb.AppendLine($"    {prop.Name[..^"Variables".Length]} {name} = {DescribeValue(value) ?? "<null>"}");
                    }
                }
            }
        }
        catch
        {
            // Variables are a nice-to-have; states/actions below are the point.
        }

        sb.AppendLine("### states");
        foreach (FsmState state in fsm.States ?? Array.Empty<FsmState>())
        {
            sb.AppendLine($"* {state.Name}");
            if (state.Transitions != null)
            {
                foreach (FsmTransition trans in state.Transitions)
                {
                    sb.AppendLine($"    -{trans.FsmEvent.Name} -> {trans.ToState}");
                }
            }

            if (state.Actions != null)
            {
                foreach (FsmStateAction action in state.Actions)
                {
                    sb.AppendLine($"    [{DescribeAction(action)}]");
                }
            }
        }

        sb.AppendLine("### global transitions");
        if (fsm.GlobalTransitions != null)
        {
            foreach (FsmTransition trans in fsm.GlobalTransitions)
            {
                sb.AppendLine($"    -{trans.FsmEvent.Name} -> {trans.ToState}");
            }
        }

        sb.AppendLine("### events");
        if (fsm.Events != null)
        {
            foreach (FsmEvent e in fsm.Events)
            {
                sb.AppendLine($"    {e.Name}");
            }
        }
    }

    private static string DescribeAction(FsmStateAction action)
    {
        var sb = new StringBuilder(action.GetType().Name);
        Type type = action.GetType();
        foreach (FieldInfo field in type.GetFields(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            try
            {
                string? described = DescribeValue(field.GetValue(action));
                if (described != null)
                {
                    sb.Append($" {field.Name}={described}");
                }
            }
            catch
            {
                // One bad field must not lose the whole dump.
            }
        }

        return sb.ToString();
    }

    private static string? DescribeValue(object? value)
    {
        if (value == null)
        {
            return null;
        }

        Type type = value.GetType();

        // PlayMaker variable wrappers (FsmString, FsmGameObject, FsmEnum, FsmBool, ...):
        // show their current Value, and note unassigned (<none>) ones briefly.
        if (type.Name.StartsWith("Fsm"))
        {
            try
            {
                PropertyInfo? isNone = type.GetProperty("IsNone");
                if (isNone?.GetValue(value) is true)
                {
                    return "<none>";
                }

                PropertyInfo? valProp = type.GetProperty("Value");
                object? inner = valProp?.GetValue(value);
                if (type.Name == "FsmOwnerDefault")
                {
                    return type.GetProperty("OwnerOption")?.GetValue(value)?.ToString();
                }

                return inner != null ? DescribeValue(inner) : "<null>";
            }
            catch
            {
                return null;
            }
        }

        if (value is string s)
        {
            return s.Length > 80 ? s[..80] : s;
        }

        if (value is UnityEngine.Object unityObject)
        {
            return unityObject.name;
        }

        if (value is IEnumerable enumerable)
        {
            var parts = new List<string>();
            foreach (object? item in enumerable)
            {
                string? d = DescribeValue(item);
                if (d != null)
                {
                    parts.Add(d);
                }

                if (parts.Count >= 6)
                {
                    break;
                }
            }

            return parts.Count > 0 ? "[" + string.Join(", ", parts) + "]" : null;
        }

        if (type.IsPrimitive || type.IsEnum || value is decimal)
        {
            return value.ToString();
        }

        return null;
    }

    private static string FullPathOf(Transform t, Transform root)
    {
        var parts = new List<string>();
        for (Transform? cur = t; cur != null && cur != root; cur = cur.parent)
        {
            parts.Add(cur.name);
        }

        parts.Reverse();
        return string.Join("/", parts);
    }
}
