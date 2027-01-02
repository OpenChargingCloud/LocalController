/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of LocalController <https://github.com/OpenChargingCloud/LocalController>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using cloud.charging.open.protocols.OpenADRv3;
using cloud.charging.open.protocols.WWCP.Node.Modbus;

using cloud.charging.open.LocalController.OpenADR;

using OpenADRValueType = cloud.charging.open.protocols.OpenADRv3.ValueType;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// What the grid connection drew, measured, in the reports on the grid
    /// operator's events (white paper "Secure Modbus", section 9.7.3, decision
    /// 5): the meters of purpose "gridConnection", added up, per interval of
    /// the event - and only where the event's report descriptors ask for it,
    /// so that nothing is sent that the grid operator did not ask for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two payload types are answered, read directly from the meters: USAGE,
    /// the energy the grid connection drew in an interval - what came in less
    /// what went back, so that an interval the site fed in is negative - in
    /// kWh unless the descriptor asks for Wh or MWh; and DEMAND, the power it
    /// drew on average over the interval, in kW unless the descriptor asks for
    /// W or MW. Each is taken from the energy registers of the meters, the
    /// first and the last reading in the interval, so that a site that the
    /// local controller cannot read for a moment is still counted right.
    /// </para>
    /// <para>
    /// An interval is reported only where every "gridConnection" meter was
    /// read in it at least twice; one that was not - a meter that did not
    /// answer, an interval that was over before the local controller saw the
    /// event, or before it started - is left out rather than guessed at. A
    /// report is sent once the last of its intervals is over, at the next
    /// poll, which is asked for then. What is measured is kept in memory: a
    /// restart measures the intervals after it, and sends nothing twice.
    /// </para>
    /// <para>
    /// Of a descriptor, StartInterval, NumIntervals, Frequency and Repeat say
    /// when a report is due and which intervals it covers; one that asks for
    /// what is to come (Historical false), for sub-intervals or open intervals
    /// (OpenADR 3.1), or in another unit is not answered, and the log says so
    /// once.
    /// </para>
    /// </remarks>
    public partial class LocalController
    {

        #region Data

        /// <summary>
        /// The payload types of a report this local controller answers from its
        /// "gridConnection" meters.
        /// </summary>
        public static readonly IReadOnlyList<String>  MeasuredPayloadTypes  = [ "USAGE", "DEMAND" ];

        private sealed class MeasuredInterval(Int32           Number,
                                              Interval_Id     Id,
                                              DateTimeOffset  Start,
                                              DateTimeOffset  End)
        {

            public Int32           Number  { get; } = Number;
            public Interval_Id     Id      { get; } = Id;
            public DateTimeOffset  Start   { get; } = Start;
            public DateTimeOffset  End     { get; } = End;

            /// <summary>
            /// Of each meter, its first and its last reading in the interval.
            /// </summary>
            public Dictionary<String, (MeterReading First, MeterReading Last)>  Readings  { get; } = new (StringComparer.OrdinalIgnoreCase);

        }

        private sealed class DueReport(String  PayloadType,
                                       String  Units,
                                       Int32   At,
                                       Int32   From)
        {
            public String   PayloadType  { get; } = PayloadType;
            public String   Units        { get; } = Units;
            public Int32    At           { get; } = At;
            public Int32    From         { get; } = From;
            public Boolean  PollAsked    { get; set; }
        }

        private sealed class MeasuredEvent(Event                            Event,
                                           IReadOnlyList<MeasuredInterval>  Intervals,
                                           List<DueReport>                  Due)
        {
            public Event                            Event      { get; } = Event;
            public IReadOnlyList<MeasuredInterval>  Intervals  { get; } = Intervals;
            public List<DueReport>                  Due        { get; } = Due;
        }

        private readonly Object                             measuredLock    = new ();
        private readonly Dictionary<String, MeasuredEvent>  measuredEvents  = new (StringComparer.Ordinal);

        #endregion


        #region MeasuredReports()

        /// <summary>
        /// The events whose reports ask for what the grid connection draws:
        /// how many reports are still due, and how many intervals are measured.
        /// </summary>
        public IReadOnlyList<(String EventId, Int32 Due, Int32 Measured)> MeasuredReports()
        {
            lock (measuredLock)
                return [.. measuredEvents.Select(entry => (entry.Key,
                                                           entry.Value.Due.Count,
                                                           entry.Value.Intervals.Count(interval => interval.Readings.Count > 0)))];
        }

        #endregion


        #region (private) WatchTheMeasuredReports(Events, Unsure)

        /// <summary>
        /// Follow the events that ask for what the grid connection draws, and
        /// forget those the VTN no longer has - but not those it did not say
        /// that of.
        /// </summary>
        private void WatchTheMeasuredReports(IReadOnlyList<Event>  Events,
                                             IReadOnlySet<String>  Unsure)
        {

            lock (measuredLock)
            {

                var listed = Events.Select(gridEvent => gridEvent.Id!.Value.ToString()).ToHashSet(StringComparer.Ordinal);

                foreach (var gone in measuredEvents.Keys.Where(id => !listed.Contains(id) && !Unsure.Contains(id)).ToArray())
                    measuredEvents.Remove(gone);

                foreach (var gridEvent in Events)
                {

                    var id = gridEvent.Id!.Value.ToString();

                    if (measuredEvents.ContainsKey(id))
                        continue;

                    var asked = gridEvent.ReportDescriptors.
                                          Where(descriptor => MeasuredPayloadTypes.Contains(descriptor.PayloadType.ToString().ToUpperInvariant())).
                                          ToArray();

                    if (asked.Length == 0)
                        continue;

                    var intervals = IntervalsOf(gridEvent);
                    var due       = new List<DueReport>();

                    foreach (var descriptor in asked)
                    {

                        var payloadType = descriptor.PayloadType.ToString().ToUpperInvariant();

                        if (!descriptor.Historical)
                        {
                            LogOnce($"The event '{id}' asks for a forecast of {payloadType}, which this local controller does not make; it reports only what was measured.");
                            continue;
                        }

                        if (descriptor.ReportIntervals.ToString() != ReportIntervals.INTERVALS.ToString())
                        {
                            LogOnce($"The event '{id}' asks for {payloadType} in {descriptor.ReportIntervals}, and this local controller reports per interval of the event only.");
                            continue;
                        }

                        if (UnitOf(payloadType, descriptor.Units?.ToString()) is not String units)
                        {
                            LogOnce($"The event '{id}' asks for {payloadType} in '{descriptor.Units}', which is no unit of {(payloadType == "USAGE" ? "energy" : "power")} this local controller knows.");
                            continue;
                        }

                        if (intervals.Count == 0)
                        {
                            LogOnce($"The event '{id}' asks for {payloadType}, but none of its intervals says when it begins and ends.");
                            continue;
                        }

                        foreach (var (at, from) in ReportPoints(descriptor, intervals.Count))
                            due.Add(new DueReport(payloadType, units, at, from));

                    }

                    if (due.Count > 0)
                        measuredEvents[id] = new MeasuredEvent(gridEvent, intervals, due);

                }

            }

        }

        #endregion

        #region (private) LogOnce(Problem)

        /// <summary>
        /// Say what of an event is not answered, once - as an event that could
        /// not be read is said once, not at every poll.
        /// </summary>
        private void LogOnce(String Problem)
        {
            lock (passedOver)
            {
                if (!passedOver.Add(Problem))
                    return;
            }
            Log.Warning(Problem, "openadr", "report");
        }

        #endregion

        #region (private static) IntervalsOf(Event)

        /// <summary>
        /// The intervals of an event, each with its start and its end - as the
        /// limits of an event are read, see <see cref="GridLimit.Of"/>; one
        /// without an end cannot be measured, and is left out.
        /// </summary>
        private static IReadOnlyList<MeasuredInterval> IntervalsOf(Event Event)
        {

            var intervals  = new List<MeasuredInterval>();
            var period     = Event.IntervalPeriod;
            var next       = period?.Start;
            var number     = 0;

            foreach (var interval in Event.Intervals)
            {

                var start     = interval.IntervalPeriod?.Start    ?? next;
                var duration  = interval.IntervalPeriod?.Duration ?? period?.Duration;

                if (start is DateTimeOffset begins && duration is TimeSpan length && length > TimeSpan.Zero)
                {
                    intervals.Add(new MeasuredInterval(number, interval.Id, begins, begins + length));
                    next = begins + length;
                }
                else
                    next = null;

                number++;

            }

            return intervals;

        }

        #endregion

        #region (private static) ReportPoints(Descriptor, Count)

        /// <summary>
        /// After which interval a report is due - the last one, unless the
        /// descriptor says another, then every Frequency intervals, Repeat
        /// times - and which interval it begins with: NumIntervals before it,
        /// or, where it says -1, the first one not reported yet.
        /// </summary>
        private static IEnumerable<(Int32 At, Int32 From)> ReportPoints(ReportDescriptor  Descriptor,
                                                                         Int32             Count)
        {

            var last = Count - 1;

            if (Descriptor.StartInterval < 0)
            {
                yield return (last, Descriptor.NumIntervals > 0 ? Math.Max(0, last - Descriptor.NumIntervals + 1) : 0);
                yield break;
            }

            var frequency  = Descriptor.Frequency    > 0 ? Descriptor.Frequency
                           : Descriptor.NumIntervals > 0 ? Descriptor.NumIntervals
                           : 1;

            var at         = Math.Min(Descriptor.StartInterval, last);
            var previous   = -1;
            var made       = 0;

            while (at <= last && (Descriptor.Repeat < 0 || made < Math.Max(1, Descriptor.Repeat)))
            {

                yield return (at, Descriptor.NumIntervals > 0 ? Math.Max(0, at - Descriptor.NumIntervals + 1) : previous + 1);

                previous  = at;
                at       += frequency;
                made++;

            }

        }

        #endregion

        #region (private static) UnitOf(PayloadType, Units)

        private static String? UnitOf(String PayloadType, String? Units)

            => (PayloadType, Units?.ToUpperInvariant()) switch {
                   ("USAGE",  null or "KWH")  => "KWH",
                   ("USAGE",  "WH")           => "WH",
                   ("USAGE",  "MWH")          => "MWH",
                   ("DEMAND", null or "KW")   => "KW",
                   ("DEMAND", "W")            => "W",
                   ("DEMAND", "MW")           => "MW",
                   _                          => null
               };

        #endregion


        #region (private) NoteTheGridConnection()

        /// <summary>
        /// What the "gridConnection" meters read now, into each interval it is
        /// of; and a poll asked for where a report has become due. Once a
        /// second, with the meters' news.
        /// </summary>
        private void NoteTheGridConnection()
        {

            var pollNow = false;
            var now     = TimeProvider.GetUtcNow();

            lock (measuredLock)
            {

                if (measuredEvents.Count == 0)
                    return;

                foreach (var (id, settings) in ConfiguredMeters())
                {

                    if (settings.Purpose != MeterPurpose.GridConnection ||
                        MeterReaderOf(id)?.Reading is not MeterReading reading ||
                        reading.Imported_Wh is null)
                        continue;

                    foreach (var measured in measuredEvents.Values)
                        foreach (var interval in measured.Intervals)
                            if (interval.Start <= reading.At && reading.At < interval.End)
                                interval.Readings[id] = interval.Readings.TryGetValue(id, out var before)
                                                            ? (before.First, reading)
                                                            : (reading, reading);

                }

                foreach (var measured in measuredEvents.Values)
                    foreach (var report in measured.Due)
                        if (!report.PollAsked && measured.Intervals[report.At].End <= now)
                        {
                            report.PollAsked  = true;
                            pollNow           = true;
                        }

            }

            if (pollNow)
                PollSoon();

        }

        #endregion

        #region (private) SendTheMeasuredReports(Client, CancellationToken)

        /// <summary>
        /// Every report whose last interval is over, sent.
        /// </summary>
        private async Task SendTheMeasuredReports(IVTNClient         Client,
                                                  CancellationToken  CancellationToken)
        {

            var now      = TimeProvider.GetUtcNow();
            var meters   = ConfiguredMeters().Where(meter => meter.Settings.Purpose == MeterPurpose.GridConnection).
                                              Select(meter => meter.Id).
                                              ToArray();
            var sending  = new List<(String EventId, DueReport Due, Report? Report)>();

            lock (measuredLock)
            {
                foreach (var (id, measured) in measuredEvents)
                    foreach (var due in measured.Due.Where(due => measured.Intervals[due.At].End <= now))
                        sending.Add((id, due, MeasuredReport(measured, due, meters, Client.ClientID)));
            }

            foreach (var (id, due, report) in sending)
            {

                if (report is null)
                    Log.Info($"The grid operator asked for {due.PayloadType} of the event '{id}' up to its interval {due.At}, and none of those intervals was measured at the grid connection{(meters.Length == 0 ? " - this local controller reads no meter of purpose gridConnection" : "")}; nothing is sent.", "openadr", "report");

                else
                {

                    try
                    {

                        await Client.PostReport(report, CancellationToken).ConfigureAwait(false);

                        Log.Info($"This local controller reported to the grid operator what the grid connection drew in the event '{id}': {report.ReportName}.", "openadr", "report", "meter");

                    }
                    catch (VTNException e) when (e.Status is System.Net.HttpStatusCode status &&
                                                 (Int32) status is >= 400 and < 500 &&
                                                 status is not System.Net.HttpStatusCode.Unauthorized
                                                       and not System.Net.HttpStatusCode.RequestTimeout
                                                       and not System.Net.HttpStatusCode.TooManyRequests)
                    {
                        Log.Warning($"The report on what the grid connection drew in the event '{id}' was refused, and is not sent again: {e.Message}", "openadr", "report");
                    }

                }

                lock (measuredLock)
                {
                    if (measuredEvents.TryGetValue(id, out var measured))
                    {
                        measured.Due.Remove(due);
                        if (measured.Due.Count == 0)
                            measuredEvents.Remove(id);
                    }
                }

            }

        }

        #endregion

        #region (private) MeasuredReport(Event, Due, Meters, ClientName)

        /// <summary>
        /// The report a descriptor asked for, of the intervals measured; null
        /// where none was.
        /// </summary>
        private Report? MeasuredReport(MeasuredEvent           Measured,
                                       DueReport               Due,
                                       IReadOnlyList<String>   Meters,
                                       String                  ClientName)
        {

            if (Meters.Count == 0)
                return null;

            var intervals = new List<Interval>();
            var numbers   = new List<Int32>();

            for (var index = Due.From; index <= Due.At; index++)
            {

                var interval = Measured.Intervals[index];

                if (!Meters.All(meter => interval.Readings.TryGetValue(meter, out var read) && read.First.At < read.Last.At))
                    continue;

                var wh  = 0m;
                var w   = 0m;

                foreach (var meter in Meters)
                {

                    var (first, last)  = interval.Readings[meter];
                    var drawn          = (last.Imported_Wh!.Value - first.Imported_Wh!.Value) -
                                         ((last.Exported_Wh ?? 0m) - (first.Exported_Wh ?? 0m));

                    wh += drawn;
                    w  += drawn / (Decimal) (last.At - first.At).TotalHours;

                }

                var value = Due.Units switch {
                                "WH"   => wh,
                                "KWH"  => wh / 1000m,
                                "MWH"  => wh / 1000000m,
                                "W"    => w,
                                "KW"   => w / 1000m,
                                _      => w / 1000000m
                            };

                intervals.Add(new Interval(interval.Id,
                                           [ new ValuesMap(OpenADRValueType.Parse(Due.PayloadType), [ (Double) Math.Round(value, 3) ]) ],
                                           new IntervalPeriod(interval.Start, interval.End - interval.Start)));

                numbers.Add(interval.Number);

            }

            if (intervals.Count == 0)
                return null;

            return new Report(
                       Measured.Event.Id!.Value,
                       ClientName,
                       [ new ResourceReport(Node.Id.ToString(), intervals) ],
                       ReportName:          $"Measured at the grid connection: {Due.PayloadType} of interval{(numbers.Count == 1 ? "" : "s")} {String.Join(", ", numbers)}",
                       PayloadDescriptors:  [ new ReportPayloadDescriptor(PayloadType.Parse(Due.PayloadType),
                                                                          ReadingType.DIRECT_READ,
                                                                          UnitType.Parse(Due.Units)) ]
                   );

        }

        #endregion

    }

}
