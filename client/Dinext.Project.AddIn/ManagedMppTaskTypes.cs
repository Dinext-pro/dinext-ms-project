using System;
using System.Collections.Generic;
using System.Linq;
using Dinext.Project.Protocol;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ManagedMppTaskTypes
    {
        public string Field { get; set; }
        public string Catalog { get; set; }
        public CatalogEntry[] Entries { get; set; }
        public int[] TaskUids { get; set; }

        internal MSP.PjField FieldId => (MSP.PjField)Enum.Parse(typeof(MSP.PjField), Field);

        internal static ManagedMppTaskTypes Bind(MSP.Project project, IReadOnlyDictionary<int, string> taskIds,
            ManagedPlanSnapshot snapshot)
        {
            var binding = Describe(taskIds, snapshot);
            if (binding != null)
                foreach (var uid in binding.TaskUids)
                {
                    var task = project.Tasks.get_UniqueID(uid);
                    if (task == null || binding.GetTypeId(task) != snapshot.TaskTypes.Values[taskIds[uid]])
                        throw new MppTaskTypeMismatchException(uid);
                }
            return binding;
        }

        internal static ManagedMppTaskTypes Describe(IReadOnlyDictionary<int, string> taskIds, ManagedPlanSnapshot snapshot)
        {
            if (snapshot.TaskTypes == null)
                return null;
            var taskTypes = snapshot.TaskTypes;
            var uids = taskIds.Where(pair => taskTypes.Values.ContainsKey(pair.Value)).Select(pair => pair.Key).ToArray();
            if (uids.Length == 0)
                return null;
            return new ManagedMppTaskTypes
            {
                Field = taskTypes.Field, Catalog = taskTypes.Catalog,
                Entries = snapshot.EffectiveProfile.Catalogs[taskTypes.Catalog].Entries.ToArray(),
                TaskUids = uids,
            };
        }

        internal CatalogEntry[] CompatibleEntries(ManagedPlanSnapshot snapshot)
        {
            var current = snapshot.TaskTypes;
            if (current == null || current.Field != Field || current.Catalog != Catalog)
                throw new MppTaskTypeCatalogChangedException();
            var codeById = Entries.ToDictionary(entry => entry.Id, entry => entry.Code, StringComparer.Ordinal);
            var idByCode = Entries.ToDictionary(entry => entry.Code, entry => entry.Id, StringComparer.Ordinal);
            var added = new List<CatalogEntry>();
            foreach (var entry in snapshot.EffectiveProfile.Catalogs[Catalog].Entries)
            {
                if (codeById.TryGetValue(entry.Id, out var existingCode))
                {
                    if (existingCode != entry.Code)
                        throw new MppTaskTypeCatalogChangedException();
                    continue;
                }
                if (idByCode.ContainsKey(entry.Code))
                    throw new MppTaskTypeCatalogChangedException();
                added.Add(entry);
            }
            return added.Count == 0 ? Entries : Entries.Concat(added).ToArray();
        }

        internal bool Contains(int uid) => Array.IndexOf(TaskUids, uid) >= 0;

        internal string GetTypeId(MSP.Task task)
        {
            var code = task.GetField(FieldId);
            if (string.IsNullOrEmpty(code))
                return null;
            var entry = Entries.SingleOrDefault(item => string.Equals(item.Code, code, StringComparison.Ordinal));
            if (entry == null)
                throw new MppTaskTypeMismatchException(task.UniqueID);
            return entry.Id;
        }

        internal string GetCode(string typeId) => typeId == null ? string.Empty
            : Entries.SingleOrDefault(entry => entry.Id == typeId)?.Code ?? throw new MppTaskTypeCatalogChangedException();
    }

    internal sealed class MppTaskTypeCatalogChangedException : InvalidOperationException
    {
        internal MppTaskTypeCatalogChangedException() : base("task_type_catalog_changed") { }
    }
}
