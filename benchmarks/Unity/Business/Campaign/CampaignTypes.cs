using System;
using System.Collections.Generic;

namespace LuminBench
{
    public enum BenchKind : byte
    {
        None = 0,
        Light = 1,
        Heavy = 2,
        Critical = 3
    }

    [Serializable]
    public struct BenchSmall
    {
        public int Id;
        public float Weight;

        public BenchSmall(int id, float weight)
        {
            Id = id;
            Weight = weight;
        }
    }

    [Serializable]
    public struct BenchWide
    {
        public long Ticks;
        public double Ratio;
        public BenchKind Kind;
        public BenchSmall Inner;

        public BenchWide(long ticks, double ratio, BenchSmall inner, BenchKind kind)
        {
            Ticks = ticks;
            Ratio = ratio;
            Inner = inner;
            Kind = kind;
        }
    }

    // Carries managed references. A source that wants to keep the result inline has to fall back to
    // its cold path for this shape, so it is the interesting one for allocation behaviour.
    [Serializable]
    public struct BenchRefStruct
    {
        public string Name;
        public int[] Payload;
        public List<BenchSmall> Items;

        public BenchRefStruct(string name, int count)
        {
            Name = name;
            Payload = new int[count];
            Items = new List<BenchSmall>(count);
            for (var i = 0; i < count; i++)
            {
                Payload[i] = i * 3 + 1;
                Items.Add(new BenchSmall(i, i * 0.5f));
            }
        }
    }

    public sealed class BenchPayload
    {
        public int Id;
        public string Name;
        public float[] Data;

        public BenchPayload(int id, string name, int size)
        {
            Id = id;
            Name = name;
            Data = new float[size];
            for (var i = 0; i < size; i++)
            {
                Data[i] = id + i * 0.25f;
            }
        }
    }

    public sealed class BenchFrame
    {
        public int Index;
        public double Delta;
        public BenchPayload Payload;

        public BenchFrame(int index, double delta, BenchPayload payload)
        {
            Index = index;
            Delta = delta;
            Payload = payload;
        }
    }

    public sealed class BenchConfig
    {
        public string Name;
        public int[] Stages;
        public Dictionary<string, int> Weights;

        public BenchConfig(string name, int stageCount)
        {
            Name = name;
            Stages = new int[stageCount];
            Weights = new Dictionary<string, int>(stageCount);
            for (var i = 0; i < stageCount; i++)
            {
                Stages[i] = i * 7;
                Weights["stage" + i] = i * 13;
            }
        }
    }

    public static class BenchData
    {
        private static readonly string[] s_names =
        {
            "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel"
        };

        public static string Name(int seed)
        {
            var index = seed % s_names.Length;
            if (index < 0) index += s_names.Length;
            return s_names[index];
        }

        public static BenchPayload Payload(int id, int size = 8) => new BenchPayload(id, Name(id), size);

    }
}
