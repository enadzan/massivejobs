using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MassiveJobs.Core
{
    /// <summary>
    /// Acknowledges finished messages of one receiver together instead of one by one. Messages finish out of order
    /// (several run at once), so the batcher acknowledges, with one <c>multiple</c> ack, the finished messages below the
    /// oldest one still running. Finished messages above it (behind a slow job) are acknowledged one by one once there
    /// are enough of them, so they never fill the prefetch window and stall the receiver.
    /// <para>
    /// The acks go out when <see cref="Threshold"/> messages wait, when the oldest has waited
    /// <see cref="MaxDelay"/>, and on <see cref="FlushAsync"/> (the worker calls it when it has nothing to run, and
    /// before it disposes the receiver). Unacknowledged finished messages are redelivered if the receiver is lost.
    /// </para>
    /// </summary>
    internal sealed class AckBatcher
    {
        internal static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(100);

        private readonly IMessageReceiver _receiver;
        private readonly TimeProvider _timeProvider;
        private readonly object _lock = new object();

        // Acks are computed and sent under this lock, in order: a multiple ack that reached the broker after a later one
        // would name a tag that's no longer outstanding, and the broker would close the channel.
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        // Received and not settled yet (running, or about to be settled on their own).
        private readonly SortedSet<ulong> _inFlight = new SortedSet<ulong>();

        // Finished, waiting for their ack.
        private readonly SortedSet<ulong> _finished = new SortedSet<ulong>();

        private long _oldestFinishedAt;

        public AckBatcher(IMessageReceiver receiver, int threshold, TimeProvider timeProvider)
        {
            _receiver = receiver;
            _timeProvider = timeProvider;
            Threshold = Math.Max(1, threshold);
        }

        public int Threshold { get; }

        /// <summary>
        /// Reads the next message and registers it as in flight, in one step: a message read but not registered yet
        /// could otherwise be covered by another loop's multiple ack before its job ran.
        /// </summary>
        public bool TryTake(System.Threading.Channels.ChannelReader<RawMessage> reader, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RawMessage? message)
        {
            lock (_lock)
            {
                if (!reader.TryRead(out message)) return false;
                _inFlight.Add(message.DeliveryTag);
                return true;
            }
        }

        /// <summary>
        /// The message was settled on its own (acknowledged or rejected by the caller, which has already sent it).
        /// </summary>
        public void Settled(ulong deliveryTag)
        {
            lock (_lock) _inFlight.Remove(deliveryTag);
        }

        /// <summary>
        /// The message's job is done (it succeeded, or was rescheduled): it needs an ack.
        /// </summary>
        public Task FinishedAsync(ulong deliveryTag, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _inFlight.Remove(deliveryTag);
                if (_finished.Count == 0) _oldestFinishedAt = _timeProvider.GetTimestamp();
                _finished.Add(deliveryTag);

                if (!IsDue()) return Task.CompletedTask;
            }

            return SendAsync(all: false, cancellationToken);
        }

        /// <summary>
        /// Acknowledges every finished message now.
        /// </summary>
        public Task FlushAsync(CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                if (_finished.Count == 0) return Task.CompletedTask;
            }

            return SendAsync(all: true, cancellationToken);
        }

        private bool IsDue()
        {
            if (_finished.Count >= Threshold) return true;
            return _timeProvider.HasElapsed(_oldestFinishedAt, MaxDelay);
        }

        private List<(ulong Tag, bool Multiple)> TakeAcks(bool all)
        {
            var acks = new List<(ulong, bool)>();

            // Everything below the oldest message in flight is settled or finished: one multiple ack covers the
            // finished ones (settled messages are no longer outstanding at the broker, so it doesn't touch them).
            var limit = _inFlight.Count > 0 ? _inFlight.Min : ulong.MaxValue;

            ulong highestBelow = 0;
            var below = 0;
            foreach (var tag in _finished)
            {
                if (tag >= limit) break;
                highestBelow = tag;
                below++;
            }

            if (below > 0)
            {
                acks.Add((highestBelow, below > 1));
                _finished.RemoveWhere(t => t <= highestBelow);
            }

            // Behind a slow job: ack them one by one, when there are enough of them (or when flushing).
            if (_finished.Count > 0 && (all || _finished.Count >= Threshold))
            {
                foreach (var tag in _finished) acks.Add((tag, false));
                _finished.Clear();
            }

            if (_finished.Count > 0) _oldestFinishedAt = _timeProvider.GetTimestamp();

            return acks;
        }

        private async Task SendAsync(bool all, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                List<(ulong Tag, bool Multiple)> acks;
                lock (_lock)
                {
                    // Another caller may have sent them meanwhile.
                    if (_finished.Count == 0 || (!all && !IsDue())) return;
                    acks = TakeAcks(all);
                }

                foreach (var (tag, multiple) in acks)
                {
                    await _receiver.AckAsync(tag, multiple, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}
