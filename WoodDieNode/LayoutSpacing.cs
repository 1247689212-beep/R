using System;
using System.Collections.Generic;
using System.Linq;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        private sealed class LayoutSpacing
        {
            private sealed class Position
            {
                internal End Edge;
                internal double PerimeterAt, RunAt, RunLength;
                internal OutlineRun Run;
            }

            private readonly Dictionary<Piece, Position> positions = new Dictionary<Piece, Position>();
            private readonly double perimeter;

            internal LayoutSpacing(Outline outline, List<OutlineRun> runs)
            {
                foreach (End edge in outline.Edges)
                {
                    positions.Add(edge.Piece, new Position { Edge = edge, PerimeterAt = perimeter });
                    perimeter += edge.Piece.Length;
                }
                foreach (OutlineRun run in runs.Where(r => r.IsStraight))
                {
                    double at = 0, length = run.Edges.Sum(edge => edge.Piece.Length);
                    foreach (End edge in run.Edges)
                    {
                        Position position = positions[edge.Piece];
                        position.Run = run;
                        position.RunLength = length;
                        position.RunAt = at;
                        at += edge.Piece.Length;
                    }
                }
            }

            internal void Assign(Site site)
            {
                Position position = positions[site.Piece];
                double along = position.Edge.AtStart ? site.Distance : site.Piece.Length - site.Distance;
                site.PerimeterAt = position.PerimeterAt + along;
                site.RunAt = position.RunAt + along;
                site.RunLength = position.RunLength;
                site.Run = position.Run;
            }

            internal IEnumerable<double> Divisions(Piece piece)
            {
                Position position = positions[piece];
                if (position.Run == null) yield break;
                for (int divisions = 2; divisions <= 5; divisions++)
                    for (int i = 1; i < divisions; i++)
                    {
                        double along = position.RunLength * i / divisions - position.RunAt;
                        if (along >= 0 && along <= piece.Length)
                            yield return position.Edge.AtStart ? along : piece.Length - along;
                    }
            }

            internal GroupChoice[] Shortlist(List<GroupChoice> choices, Site[] initial)
            {
                GroupChoice seed = choices.First(choice => choice.Sites.SequenceEqual(initial));
                double step = perimeter / 240;
                return new[] { seed }.Concat(choices.OrderBy(choice => choice.Score + 4 * choice.MirrorError)
                    .GroupBy(choice => Tuple.Create((int)(choice.Sites[0].PerimeterAt / step),
                        (int)(choice.Sites[choice.Sites.Length - 1].PerimeterAt / step)))
                    .Select(bucket => bucket.First()).Where(choice => choice != seed).Take(64)).ToArray();
            }

            internal double Score(GroupChoice[] choices)
            {
                Site[] sites = choices.SelectMany(choice => choice.Sites).OrderBy(site => site.PerimeterAt).ToArray();
                double previous = sites[sites.Length - 1].PerimeterAt - perimeter;
                double worst = 0;
                foreach (Site site in sites)
                {
                    worst = Math.Max(worst, site.PerimeterAt - previous);
                    previous = site.PerimeterAt;
                }

                double imbalance = 0;
                foreach (var run in sites.Where(site => site.Run != null).GroupBy(site => site.Run).Where(run => run.Count() > 1))
                {
                    double expected = run.First().RunLength / (run.Count() + 1);
                    int index = 1;
                    foreach (Site site in run.OrderBy(site => site.RunAt))
                    {
                        double deviation = Math.Abs(site.RunAt - expected * index++) / site.RunLength;
                        imbalance = Math.Max(imbalance, deviation);
                    }
                }
                return 4 * worst * sites.Length / perimeter + 10 * imbalance +
                    choices.Average(choice => 0.20 * choice.Score + 6 * choice.MirrorError);
            }
        }
    }
}
