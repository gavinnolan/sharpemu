// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Generic;
using System.Threading;

namespace SharpEmu.ShaderCompiler.Resources;

// LOCAL DIAGNOSTIC: how many value graphs and resource plans are still reachable, beside how many were built, so the render
// profile shows whether a cache keeps every program's analysis alive.
public static class AnalysisLiveObjects
{
    private static readonly Lock Gate = new();
    private static readonly List<WeakReference> Graphs = [];
    private static readonly List<WeakReference> Plans = [];
    private static long _graphsBuilt;
    private static long _plansBuilt;

    internal static void AddGraph(ScalarValueGraph graph)
    {
        Interlocked.Increment(ref _graphsBuilt);
        lock (Gate) Graphs.Add(new WeakReference(graph));
    }

    internal static void AddPlan(ShaderResourcePlan plan)
    {
        Interlocked.Increment(ref _plansBuilt);
        lock (Gate) Plans.Add(new WeakReference(plan));
    }

    public static string TakeReport()
    {
        int graphs, plans;
        long values = 0;
        lock (Gate)
        {
            Graphs.RemoveAll(static reference => !reference.IsAlive);
            Plans.RemoveAll(static reference => !reference.IsAlive);
            graphs = Graphs.Count;
            plans = Plans.Count;
            foreach (var reference in Graphs)
                if (reference.Target is ScalarValueGraph graph) values += graph.Values.Count;
        }

        return $"[PERF][ANALYSIS_LIVE] graphs={graphs} plans={plans} graph_values={values} graphs_built={Interlocked.Read(ref _graphsBuilt)} " +
            $"plans_built={Interlocked.Read(ref _plansBuilt)}";
    }
}
