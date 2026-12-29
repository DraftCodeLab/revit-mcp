using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class ProjectParameterBindingService
    {
        public static ManageProjectParametersResult InspectBindings(
            Document doc, Application app, ManageProjectParametersRequest req, ManageProjectParametersResult result)
        {
            result.SharedParametersFile = app.SharedParametersFilename;
            var spById = ProjectParameterSharedFileService.CollectSharedParameterElementsById(doc);
            var boundDefIds = new HashSet<long>();

            Guid? filterGuid = ProjectParameterSharedFileService.TryParseGuid(req.Guid);
            string? nameFilter = string.IsNullOrWhiteSpace(req.NameFilter) ? null : req.NameFilter!.Trim();
            Category? filterCat = !string.IsNullOrWhiteSpace(req.Category)
                ? ProjectParameterBindingHelpers.TryResolveBindableCategory(doc, req.Category!) : null;

            var all = new List<ProjectParameterBindingInfo>();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is not Definition def || iter.Current is not ElementBinding binding) continue;
                var idef = def as InternalDefinition;
                long defId = idef != null ? idef.Id.ToLongId() : -1L;
                if (defId > 0) boundDefIds.Add(defId);

                spById.TryGetValue(defId, out SharedParameterElement? spElem);
                bool isShared = spElem != null;
                if (req.SharedOnly && !isShared) continue;
                if (filterGuid.HasValue && (spElem == null || spElem.GuidValue != filterGuid.Value)) continue;
                if (nameFilter != null && !ProjectParameterSharedFileService.MatchesFilter(def.Name, nameFilter)) continue;

                var catRefs = new List<ProjectCategoryRef>();
                bool matchedCat = filterCat == null && string.IsNullOrWhiteSpace(req.Category);
                foreach (Category c in binding.Categories)
                {
                    if (c == null) continue;
                    var cref = ProjectParameterBindingHelpers.ToCategoryRef(c);
                    catRefs.Add(cref);
                    if (!matchedCat)
                    {
                        if (filterCat != null && c.Id.ToLongId() == filterCat.Id.ToLongId()) matchedCat = true;
                        else if (!string.IsNullOrWhiteSpace(req.Category) &&
                                 (ProjectParameterSharedFileService.MatchesFilter(c.Name, req.Category!) ||
                                  (cref.BuiltInCategory != null && ProjectParameterSharedFileService.MatchesFilter(cref.BuiltInCategory, req.Category!))))
                            matchedCat = true;
                    }
                }
                if (!matchedCat) continue;

                all.Add(new ProjectParameterBindingInfo
                {
                    Name = def.Name, DefinitionId = defId, IsShared = isShared, Guid = spElem?.GuidValue.ToString(),
                    BindingKind = binding is InstanceBinding ? "instance" : (binding is TypeBinding ? "type" : binding.GetType().Name),
                    ParameterGroup = ProjectParameterBindingHelpers.FormatParameterGroup(def),
                    DataType = ProjectParameterBindingHelpers.FormatDataType(def),
                    VariesAcrossGroups = idef?.VariesAcrossGroups,
                    CategoryCount = catRefs.Count,
                    Categories = catRefs.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList()
                });
            }

            all.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            int limit = req.Limit <= 0 ? 200 : Math.Min(req.Limit, 1000);
            result.TotalCount = all.Count;
            result.Truncated = all.Count > limit;
            result.Bindings = result.Truncated ? all.Take(limit).ToList() : all;
            result.ReturnedCount = result.Bindings.Count;

            if (req.IncludeUnboundShared)
            {
                var unbound = new List<UnboundSharedParameterInfo>();
                foreach (var kv in spById)
                {
                    if (boundDefIds.Contains(kv.Key)) continue;
                    var sp = kv.Value;
                    var def = sp.GetDefinition();
                    string defName = def?.Name ?? sp.Name;
                    if (filterGuid.HasValue && sp.GuidValue != filterGuid.Value) continue;
                    if (nameFilter != null && !ProjectParameterSharedFileService.MatchesFilter(defName, nameFilter)) continue;

                    unbound.Add(new UnboundSharedParameterInfo
                    {
                        ElementId = kv.Key, Name = defName, Guid = sp.GuidValue.ToString(),
                        DataType = def != null ? ProjectParameterBindingHelpers.FormatDataType(def) : null
                    });
                }
                unbound.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                result.UnboundSharedParameters = unbound.Take(limit).ToList();
            }

            if (req.IncludeBindableCategories)
            {
                result.BindableCategories = doc.Settings.Categories.Cast<Category>()
                    .Where(c => c != null && c.AllowsBoundParameters)
                    .Select(ProjectParameterBindingHelpers.ToCategoryRef)
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            result.Success = true;
            result.Message = $"Found {result.TotalCount} project parameter binding(s)" + (result.Truncated ? $" (returned {result.ReturnedCount})." : ".");
            return result;
        }

        public static ManageProjectParametersResult Bind(
            Document doc, Application app, ManageProjectParametersRequest req, ManageProjectParametersResult result)
        {
            var items = ProjectParameterBindingHelpers.BuildItemList(req);
            if (items.Count == 0)
                return ProjectParameterSharedFileService.Fail(result, "Provide 'name'/'guid' + 'categories' or non-empty 'items[]' for 'bind'.");

            var warnings = new List<WarningRecord>();
            var outcomes = new List<ProjectParameterActionOutcome>();
            var spById = ProjectParameterSharedFileService.CollectSharedParameterElementsById(doc);
            var existingBindings = ProjectParameterBindingHelpers.SnapshotExistingBindings(doc, spById);
            var unboundByGuid = new Dictionary<Guid, SharedParameterElement>();
            var unboundByName = new Dictionary<string, SharedParameterElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in spById)
            {
                if (existingBindings.ByDefId.ContainsKey(kv.Key)) continue;
                var sp = kv.Value;
                unboundByGuid[sp.GuidValue] = sp;
                string nm = sp.GetDefinition()?.Name ?? sp.Name;
                if (!string.IsNullOrWhiteSpace(nm) && !unboundByName.ContainsKey(nm)) unboundByName[nm] = sp;
            }

            bool needsFop = items.Any(it =>
                !ProjectParameterBindingHelpers.TryFindExistingBinding(existingBindings, it.Guid, it.Name, out _) &&
                !ProjectParameterBindingHelpers.TryFindUnboundShared(unboundByGuid, unboundByName, it.Guid, it.Name, out _));

            Func<DefinitionFile?, string?, ManageProjectParametersResult> run = (defFile, effectivePath) =>
            {
                result.SharedParametersFile = effectivePath ?? app.SharedParametersFilename;
                using var tx = RevitTransactionHandle.Start(doc, HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, "Bind project parameters"));
                int succeeded = 0;

                foreach (var item in items)
                {
                    if (BindSingleItem(doc, app, req, item, defFile, effectivePath, existingBindings, unboundByGuid, unboundByName, outcomes, warnings))
                        succeeded++;
                }

                if (succeeded > 0) tx.Commit(); else tx.RollBack();
                return FinalizeOutcomes(result, outcomes, warnings, succeeded, $"Processed {outcomes.Count} parameter(s): {succeeded} succeeded, {outcomes.Count - succeeded} failed.", "One or more parameters failed to bind.");
            };

            return needsFop ? ProjectParameterSharedFileService.WithSharedParameterFileReadOnly(app, req.SharedParametersFile, run) : run(null, app.SharedParametersFilename);
        }

        public static ManageProjectParametersResult UpdateBinding(
            Document doc, Application app, ManageProjectParametersRequest req, ManageProjectParametersResult result)
        {
            var items = ProjectParameterBindingHelpers.BuildItemList(req);
            if (items.Count == 0)
                return ProjectParameterSharedFileService.Fail(result, "Provide 'name'/'guid' or non-empty 'items[]' for 'update_binding'.");

            var warnings = new List<WarningRecord>();
            var outcomes = new List<ProjectParameterActionOutcome>();
            var existingBindings = ProjectParameterBindingHelpers.SnapshotExistingBindings(doc, ProjectParameterSharedFileService.CollectSharedParameterElementsById(doc));

            using var tx = RevitTransactionHandle.Start(doc, HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, "Update project parameter bindings"));
            int succeeded = 0;

            foreach (var item in items)
            {
                if (UpdateSingleItem(doc, app, req, item, existingBindings, outcomes, warnings))
                    succeeded++;
            }

            if (succeeded > 0) tx.Commit(); else tx.RollBack();
            return FinalizeOutcomes(result, outcomes, warnings, succeeded, $"Updated {succeeded}/{outcomes.Count} parameter binding(s).", "One or more binding updates failed.");
        }

        public static ManageProjectParametersResult RemoveBinding(Document doc, ManageProjectParametersRequest req, ManageProjectParametersResult result)
        {
            if (!req.ConfirmDelete)
                return ProjectParameterSharedFileService.Fail(result, "Removing a project parameter binding permanently deletes its stored values across the model. Pass confirmDelete: true to proceed.");
            if (string.IsNullOrWhiteSpace(req.Name) && string.IsNullOrWhiteSpace(req.Guid))
                return ProjectParameterSharedFileService.Fail(result, "Provide 'name' or 'guid' for 'remove_binding'.");

            var existingBindings = ProjectParameterBindingHelpers.SnapshotExistingBindings(doc, ProjectParameterSharedFileService.CollectSharedParameterElementsById(doc));
            if (!ProjectParameterBindingHelpers.TryFindExistingBinding(existingBindings, req.Guid, req.Name, out ExistingBindingEntry? existing) || existing == null)
                return ProjectParameterSharedFileService.Fail(result, $"Project parameter binding '{req.Name ?? req.Guid}' not found.");

            using var tx = RevitTransactionHandle.Start(doc, HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, $"Remove parameter binding '{existing.Definition.Name}'"));
            if (!doc.ParameterBindings.Remove(existing.Definition))
            {
                tx.RollBack();
                return ProjectParameterSharedFileService.Fail(result, $"Revit ParameterBindings.Remove returned false for '{existing.Definition.Name}'.");
            }
            tx.Commit();

            result.Success = true;
            result.TotalCount = 1;
            result.ReturnedCount = 1;
            result.Outcomes = new List<ProjectParameterActionOutcome>
            {
                new ProjectParameterActionOutcome
                {
                    Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "removed",
                    BindingKind = existing.BindingKind, CategoryCount = 0, RemovedCategoryCount = existing.Binding.Categories.Size,
                    Message = $"Removed project parameter binding '{existing.Definition.Name}'."
                }
            };
            result.Message = $"Removed project parameter binding '{existing.Definition.Name}'.";
            return result;
        }

        private static bool BindSingleItem(
            Document doc, Application app, ManageProjectParametersRequest req, ProjectParameterBindingItem item,
            DefinitionFile? defFile, string? effectivePath, ExistingBindingsSnapshot existingBindings,
            Dictionary<Guid, SharedParameterElement> unboundByGuid, Dictionary<string, SharedParameterElement> unboundByName,
            List<ProjectParameterActionOutcome> outcomes, List<WarningRecord> warnings)
        {
            string label = !string.IsNullOrWhiteSpace(item.Name) ? item.Name! : (item.Guid ?? "<unnamed>");
            bool merge = item.MergeCategories ?? req.MergeCategories;
            string? requestedKind = ProjectParameterBindingHelpers.NormalizeBindingKind(item.BindingKind ?? req.BindingKind ?? "instance");
            if (requestedKind == null)
            {
                outcomes.Add(new ProjectParameterActionOutcome { Name = label, Guid = item.Guid, Status = "failed", Message = $"Invalid bindingKind '{item.BindingKind ?? req.BindingKind}'. Use 'instance' or 'type'." });
                return false;
            }

            var resolvedCats = ProjectParameterBindingHelpers.ResolveCategories(doc, item.Categories ?? req.Categories, warnings);
            if (resolvedCats.Count == 0)
            {
                outcomes.Add(new ProjectParameterActionOutcome { Name = label, Guid = item.Guid, Status = "failed", Message = "No valid bindable categories resolved from 'categories'." });
                return false;
            }

            if (ProjectParameterBindingHelpers.TryFindExistingBinding(existingBindings, item.Guid, item.Name, out ExistingBindingEntry? existing) && existing != null)
            {
                if (!string.Equals(existing.BindingKind, requestedKind, StringComparison.OrdinalIgnoreCase))
                {
                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", BindingKind = existing.BindingKind,
                        Message = $"Parameter '{existing.Definition.Name}' is already bound as '{existing.BindingKind}'. Changing Instance <-> Type is not allowed; use remove_binding(confirmDelete: true) first."
                    });
                    return false;
                }

                if (!merge)
                {
                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "unchanged", BindingKind = existing.BindingKind,
                        ParameterGroup = ProjectParameterBindingHelpers.FormatParameterGroup(existing.Definition),
                        CategoryCount = existing.Binding.Categories.Size, Message = "Already bound (mergeCategories=false)."
                    });
                    return true;
                }

                var catSet = ProjectParameterBindingHelpers.CopyCategorySet(app, existing.Binding.Categories, out var existingCatIds);
                int added = 0;
                foreach (Category c in resolvedCats) if (existingCatIds.Add(c.Id.ToLongId())) { catSet.Insert(c); added++; }

                bool groupChanged = !string.IsNullOrWhiteSpace(item.ParameterGroup ?? req.ParameterGroup);
                if (added == 0 && !groupChanged && !item.VariesAcrossGroups.HasValue)
                {
                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "unchanged", BindingKind = existing.BindingKind,
                        ParameterGroup = ProjectParameterBindingHelpers.FormatParameterGroup(existing.Definition),
                        CategoryCount = catSet.Size, Message = "All requested categories are already bound."
                    });
                    return true;
                }

                ElementBinding updatedBinding = existing.BindingKind == "instance" ? (ElementBinding)app.Create.NewInstanceBinding(catSet) : app.Create.NewTypeBinding(catSet);
                if (!ProjectParameterBindingHelpers.ReInsertBinding(doc, existing.Definition, updatedBinding, item.ParameterGroup ?? req.ParameterGroup))
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", Message = "Revit ParameterBindings.ReInsert returned false." });
                    return false;
                }

                if (existing.BindingKind == "instance" && item.VariesAcrossGroups.HasValue && existing.Definition is InternalDefinition idef)
                    ProjectParameterBindingHelpers.TrySetVariesAcrossGroups(doc, idef, item.VariesAcrossGroups.Value, warnings);

                existing.Binding = updatedBinding;
                outcomes.Add(new ProjectParameterActionOutcome
                {
                    Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "merged", BindingKind = existing.BindingKind,
                    ParameterGroup = ProjectParameterBindingHelpers.FormatParameterGroup(existing.Definition),
                    CategoryCount = catSet.Size, AddedCategoryCount = added, Message = $"Merged +{added} category(ies) into existing binding."
                });
                return true;
            }

            Definition? targetDef;
            Guid? targetGuid;
            if (ProjectParameterBindingHelpers.TryFindUnboundShared(unboundByGuid, unboundByName, item.Guid, item.Name, out SharedParameterElement? unboundSp) && unboundSp != null)
            {
                targetDef = unboundSp.GetDefinition();
                targetGuid = unboundSp.GuidValue;
            }
            else
            {
                if (defFile == null)
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = label, Guid = item.Guid, Status = "failed", Message = $"Parameter '{label}' is not in the project and Shared Parameters File could not be opened ('{effectivePath}')." });
                    return false;
                }
                ExternalDefinition? extDef = ProjectParameterSharedFileService.FindInSharedFile(defFile, item.Guid, item.Name, item.GroupName ?? req.GroupName, out string? lookupError);
                if (extDef == null)
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = label, Guid = item.Guid, Status = "failed", Message = lookupError ?? $"Shared parameter '{label}' was not found in '{effectivePath}'." });
                    return false;
                }
                targetDef = extDef;
                targetGuid = extDef.GUID;
            }

            var newCatSet = app.Create.NewCategorySet();
            foreach (Category c in resolvedCats) newCatSet.Insert(c);
            ElementBinding newBinding = requestedKind == "instance" ? (ElementBinding)app.Create.NewInstanceBinding(newCatSet) : app.Create.NewTypeBinding(newCatSet);

            if (!ProjectParameterBindingHelpers.InsertBinding(doc, targetDef, newBinding, item.ParameterGroup ?? req.ParameterGroup))
            {
                outcomes.Add(new ProjectParameterActionOutcome { Name = targetDef.Name, Guid = targetGuid?.ToString(), Status = "failed", Message = "Revit ParameterBindings.Insert returned false." });
                return false;
            }

            InternalDefinition? createdIdef = ProjectParameterBindingHelpers.FindInternalDefinitionByName(doc, targetDef.Name);
            if (requestedKind == "instance" && item.VariesAcrossGroups.HasValue && createdIdef != null)
                ProjectParameterBindingHelpers.TrySetVariesAcrossGroups(doc, createdIdef, item.VariesAcrossGroups.Value, warnings);

            if (createdIdef != null)
                existingBindings.Add(new ExistingBindingEntry { Definition = createdIdef, Binding = newBinding, BindingKind = requestedKind, Guid = targetGuid }, createdIdef.Id.ToLongId());

            outcomes.Add(new ProjectParameterActionOutcome
            {
                Name = targetDef.Name, Guid = targetGuid?.ToString(), Status = "bound", BindingKind = requestedKind,
                ParameterGroup = createdIdef != null ? ProjectParameterBindingHelpers.FormatParameterGroup(createdIdef) : (item.ParameterGroup ?? req.ParameterGroup),
                CategoryCount = newCatSet.Size, AddedCategoryCount = newCatSet.Size,
                Message = $"Bound as {requestedKind} parameter to {newCatSet.Size} category(ies)."
            });
            return true;
        }

        private static bool UpdateSingleItem(
            Document doc, Application app, ManageProjectParametersRequest req, ProjectParameterBindingItem item,
            ExistingBindingsSnapshot existingBindings, List<ProjectParameterActionOutcome> outcomes, List<WarningRecord> warnings)
        {
            string label = !string.IsNullOrWhiteSpace(item.Name) ? item.Name! : (item.Guid ?? "<unnamed>");
            if (!ProjectParameterBindingHelpers.TryFindExistingBinding(existingBindings, item.Guid, item.Name, out ExistingBindingEntry? existing) || existing == null)
            {
                outcomes.Add(new ProjectParameterActionOutcome { Name = label, Guid = item.Guid, Status = "failed", Message = $"Project parameter binding '{label}' not found in Document.ParameterBindings." });
                return false;
            }

            string? requestedKindRaw = item.BindingKind ?? req.BindingKind;
            if (!string.IsNullOrWhiteSpace(requestedKindRaw))
            {
                string? normKind = ProjectParameterBindingHelpers.NormalizeBindingKind(requestedKindRaw!);
                if (normKind == null || !string.Equals(normKind, existing.BindingKind, StringComparison.OrdinalIgnoreCase))
                {
                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", BindingKind = existing.BindingKind,
                        Message = $"Changing bindingKind ('{existing.BindingKind}' -> '{requestedKindRaw}') is not allowed on an existing project parameter because Revit deletes stored values. Use remove_binding(confirmDelete: true) followed by bind."
                    });
                    return false;
                }
            }

            var setSpecs = item.SetCategories ?? req.SetCategories;
            string? targetGroup = item.ParameterGroup ?? req.ParameterGroup;
            bool? targetVaries = item.VariesAcrossGroups ?? req.VariesAcrossGroups;
            CategorySet newCatSet;
            int added = 0, removed = 0;

            if (setSpecs != null && setSpecs.Count > 0)
            {
                var oldIds = new HashSet<long>(existing.Binding.Categories.Cast<Category>().Where(c => c != null).Select(c => c.Id.ToLongId()));
                var resolved = ProjectParameterBindingHelpers.ResolveCategories(doc, setSpecs, warnings);
                if (resolved.Count == 0)
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", Message = "No valid bindable categories resolved from 'setCategories'." });
                    return false;
                }
                newCatSet = app.Create.NewCategorySet();
                var newIds = new HashSet<long>();
                foreach (Category c in resolved)
                    if (newIds.Add(c.Id.ToLongId())) { newCatSet.Insert(c); if (!oldIds.Contains(c.Id.ToLongId())) added++; }
                removed = oldIds.Count(id => !newIds.Contains(id));
            }
            else
            {
                var removeIds = new HashSet<long>(ProjectParameterBindingHelpers.ResolveCategories(doc, item.RemoveCategories ?? req.RemoveCategories, warnings).Select(c => c.Id.ToLongId()));
                var addCats = ProjectParameterBindingHelpers.ResolveCategories(doc, item.AddCategories ?? req.AddCategories, warnings);
                newCatSet = app.Create.NewCategorySet();
                var finalIds = new HashSet<long>();
                foreach (Category c in existing.Binding.Categories.Cast<Category>().Where(c => c != null))
                {
                    if (removeIds.Contains(c.Id.ToLongId())) { removed++; continue; }
                    if (finalIds.Add(c.Id.ToLongId())) newCatSet.Insert(c);
                }
                foreach (Category c in addCats)
                    if (finalIds.Add(c.Id.ToLongId())) { newCatSet.Insert(c); added++; }

                if (newCatSet.Size == 0)
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", Message = "Resulting CategorySet would be empty. Use remove_binding(confirmDelete: true) to delete a binding." });
                    return false;
                }
            }

            bool needsReinsert = added > 0 || removed > 0 || !string.IsNullOrWhiteSpace(targetGroup);
            if (needsReinsert)
            {
                ElementBinding updatedBinding = existing.BindingKind == "instance" ? (ElementBinding)app.Create.NewInstanceBinding(newCatSet) : app.Create.NewTypeBinding(newCatSet);
                if (!ProjectParameterBindingHelpers.ReInsertBinding(doc, existing.Definition, updatedBinding, targetGroup))
                {
                    outcomes.Add(new ProjectParameterActionOutcome { Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = "failed", Message = "Revit ParameterBindings.ReInsert returned false." });
                    return false;
                }
                existing.Binding = updatedBinding;
            }

            bool variesUpdated = false;
            if (targetVaries.HasValue)
            {
                if (existing.BindingKind != "instance")
                    warnings.Add(new WarningRecord { Severity = "Warning", Message = $"Parameter '{existing.Definition.Name}' is a Type parameter; 'variesAcrossGroups' only applies to Instance parameters and was ignored." });
                else if (existing.Definition is InternalDefinition idef)
                    variesUpdated = ProjectParameterBindingHelpers.TrySetVariesAcrossGroups(doc, idef, targetVaries.Value, warnings);
            }

            outcomes.Add(new ProjectParameterActionOutcome
            {
                Name = existing.Definition.Name, Guid = existing.Guid?.ToString(), Status = (needsReinsert || variesUpdated) ? "updated" : "unchanged",
                BindingKind = existing.BindingKind, ParameterGroup = ProjectParameterBindingHelpers.FormatParameterGroup(existing.Definition),
                CategoryCount = newCatSet.Size, AddedCategoryCount = added, RemovedCategoryCount = removed,
                Message = (needsReinsert || variesUpdated) ? $"Updated binding (+{added}/-{removed} categories, total {newCatSet.Size})." : "No changes required."
            });
            return true;
        }

        private static ManageProjectParametersResult FinalizeOutcomes(
            ManageProjectParametersResult result, List<ProjectParameterActionOutcome> outcomes, List<WarningRecord> warnings,
            int succeeded, string message, string fallbackError)
        {
            result.Outcomes = outcomes;
            result.TotalCount = outcomes.Count;
            result.ReturnedCount = outcomes.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = succeeded > 0 && outcomes.All(o => o.Status != "failed");
            result.Message = message;
            if (!result.Success)
                result.ErrorMessage = outcomes.FirstOrDefault(o => o.Status == "failed")?.Message ?? fallbackError;
            return result;
        }
    }
}
