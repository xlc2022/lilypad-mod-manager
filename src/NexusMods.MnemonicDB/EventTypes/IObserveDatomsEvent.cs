using System;
using DynamicData;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.DatomIterators;

namespace NexusMods.MnemonicDB.EventTypes;

public interface IObserveDatomsEvent : IEvent
{
    public IObserver<ChangeSet<Datom, DatomKey, IDb>> Observer { get; }

    internal (Datom From, Datom To, IObserver<ChangeSet<Datom, DatomKey, IDb>> Observer) Prime(IDb db);
}
