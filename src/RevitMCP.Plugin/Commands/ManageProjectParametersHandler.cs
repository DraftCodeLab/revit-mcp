using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    public static class ManageProjectParametersHandler
    {
        public static ManageProjectParametersResult Execute(UIApplication uiApp, ManageProjectParametersRequest request)
        {
            request ??= new ManageProjectParametersRequest();
            string action = (request.Action ?? "inspect_bindings").Trim().ToLowerInvariant();
            var result = new ManageProjectParametersResult { Action = action };

            try
            {
                Document? doc = uiApp.ActiveUIDocument?.Document;
                if (doc == null)
                {
                    result.Success = false;
                    result.ErrorMessage = "No active Revit document is open.";
                    return result;
                }

                if (doc.IsFamilyDocument)
                {
                    result.Success = false;
                    result.ErrorMessage = "Active document is a family (.rfa). Use 'family_parameters' for Family Editor parameters; 'manage_project_parameters' operates on project (.rvt) documents.";
                    return result;
                }

                return action switch
                {
                    "inspect_bindings" => HandleInspectBindings(doc, uiApp.Application, request, result),
                    "inspect_shared_file" => HandleInspectSharedFile(doc, uiApp.Application, request, result),
                    "bind" => HandleBind(doc, uiApp.Application, request, result),
                    "update_binding" => HandleUpdateBinding(doc, uiApp.Application, request, result),
                    "remove_binding" => HandleRemoveBinding(doc, request, result),
                    _ => Fail(result, $"Unknown action '{request.Action}'. Supported: inspect_bindings, inspect_shared_file, bind, update_binding, remove_binding.")
                };
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
                return result;
            }
        }

        // ------------------------------------------------------------------
        // 1. inspect_bindings
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult HandleInspectBindings(
            Document doc,
            Application app,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            result.SharedParametersFile = app.SharedParametersFilename;
            var spById = CollectSharedParameterElementsById(doc);
            var boundDefIds = new HashSet<long>();

            Guid? filterGuid = TryParseGuid(req.Guid);
            string? nameFilter = string.IsNullOrWhiteSpace(req.NameFilter) ? null : req.NameFilter!.Trim();
            Category? filterCat = !string.IsNullOrWhiteSpace(req.Category)
                ? TryResolveBindableCategory(doc, req.Category!)
                : null;

            var all = new List<ProjectParameterBindingInfo>();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is not Definition def || iter.Current is not ElementBinding binding)
                    continue;

                var idef = def as InternalDefinition;
                long defId = idef != null ? idef.Id.ToLongId() : -1L;
                if (defId > 0) boundDefIds.Add(defId);

                spById.TryGetValue(defId, out SharedParameterElement? spElem);
                bool isShared = spElem != null;
                string? guidStr = spElem?.GuidValue.ToString();

                if (req.SharedOnly && !isShared) continue;
                if (filterGuid.HasValue && (spElem == null || spElem.GuidValue != filterGuid.Value)) continue;
                if (nameFilter != null && !MatchesFilter(def.Name, nameFilter)) continue;

                var catRefs = new List<ProjectCategoryRef>();
                bool matchedCat = filterCat == null && string.IsNullOrWhiteSpace(req.Category);
                foreach (Category c in binding.Categories)
                {
                    if (c == null) continue;
                    var cref = ToCategoryRef(c);
                    catRefs.Add(cref);
                    if (!matchedCat)
                    {
                        if (filterCat != null && c.Id.ToLongId() == filterCat.Id.ToLongId())
                            matchedCat = true;
                        else if (!string.IsNullOrWhiteSpace(req.Category) &&
                                 (MatchesFilter(c.Name, req.Category!) ||
                                  (cref.BuiltInCategory != null && MatchesFilter(cref.BuiltInCategory, req.Category!))))
                            matchedCat = true;
                    }
                }
                if (!matchedCat) continue;

                all.Add(new ProjectParameterBindingInfo
                {
                    Name = def.Name,
                    DefinitionId = defId,
                    IsShared = isShared,
                    Guid = guidStr,
                    BindingKind = binding is InstanceBinding ? "instance" : (binding is TypeBinding ? "type" : binding.GetType().Name),
                    ParameterGroup = FormatParameterGroup(def),
                    DataType = FormatDataType(def),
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
                    if (nameFilter != null && !MatchesFilter(defName, nameFilter)) continue;

                    unbound.Add(new UnboundSharedParameterInfo
                    {
                        ElementId = kv.Key,
                        Name = defName,
                        Guid = sp.GuidValue.ToString(),
                        DataType = def != null ? FormatDataType(def) : null
                    });
                }
                unbound.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                result.UnboundSharedParameters = unbound.Take(limit).ToList();
            }

            if (req.IncludeBindableCategories)
            {
                result.BindableCategories = doc.Settings.Categories
                    .Cast<Category>()
                    .Where(c => c != null && c.AllowsBoundParameters)
                    .Select(ToCategoryRef)
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            result.Success = true;
            result.Message = $"Found {result.TotalCount} project parameter binding(s)" +
                             (result.Truncated ? $" (returned {result.ReturnedCount})." : ".");
            return result;
        }

        // ------------------------------------------------------------------
        // 2. inspect_shared_file (strictly read-only)
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult HandleInspectSharedFile(
            Document doc,
            Application app,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            var spById = CollectSharedParameterElementsById(doc);
            var projectGuids = new HashSet<Guid>(spById.Values.Select(e => e.GuidValue));
            var boundGuids = CollectBoundSharedGuids(doc, spById);

            Guid? filterGuid = TryParseGuid(req.Guid);
            string? groupFilter = string.IsNullOrWhiteSpace(req.GroupFilter) ? null : req.GroupFilter!.Trim();
            string? nameFilter = string.IsNullOrWhiteSpace(req.NameFilter) ? null : req.NameFilter!.Trim();

            return WithSharedParameterFileReadOnly(app, req.SharedParametersFile, (defFile, effectivePath) =>
            {
                result.SharedParametersFile = effectivePath;
                if (defFile == null)
                {
                    return Fail(result, $"Shared parameters file could not be opened: '{effectivePath}'.");
                }

                var groups = new List<string>();
                var defs = new List<SharedFileDefinitionInfo>();

                foreach (DefinitionGroup group in defFile.Groups)
                {
                    groups.Add(group.Name);
                    if (groupFilter != null && !MatchesFilter(group.Name, groupFilter)) continue;

                    foreach (Definition d in group.Definitions)
                    {
                        if (d is not ExternalDefinition ed) continue;
                        if (filterGuid.HasValue && ed.GUID != filterGuid.Value) continue;
                        if (nameFilter != null && !MatchesFilter(ed.Name, nameFilter)) continue;

                        defs.Add(new SharedFileDefinitionInfo
                        {
                            Name = ed.Name,
                            GroupName = group.Name,
                            Guid = ed.GUID.ToString(),
                            DataType = FormatDataType(ed),
                            Description = string.IsNullOrEmpty(ed.Description) ? null : ed.Description,
                            Visible = ed.Visible,
                            UserModifiable = ed.UserModifiable,
                            AlreadyInProject = projectGuids.Contains(ed.GUID),
                            AlreadyBound = boundGuids.Contains(ed.GUID)
                        });
                    }
                }

                groups.Sort(StringComparer.OrdinalIgnoreCase);
                defs.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

                int limit = req.Limit <= 0 ? 200 : Math.Min(req.Limit, 1000);
                result.SharedFileGroups = groups;
                result.TotalCount = defs.Count;
                result.Truncated = defs.Count > limit;
                result.SharedFileDefinitions = result.Truncated ? defs.Take(limit).ToList() : defs;
                result.ReturnedCount = result.SharedFileDefinitions.Count;
                result.Success = true;
                result.Message = $"Read {result.TotalCount} shared parameter definition(s) across {groups.Count} group(s) from '{Path.GetFileName(effectivePath)}'.";
                return result;
            });
        }

        // ------------------------------------------------------------------
        // 3. bind (single or batch in 1 transaction)
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult HandleBind(
            Document doc,
            Application app,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            var items = BuildItemList(req);
            if (items.Count == 0)
            {
                return Fail(result, "Provide 'name'/'guid' + 'categories' or non-empty 'items[]' for 'bind'.");
            }

            var warnings = new List<WarningRecord>();
            var outcomes = new List<ProjectParameterActionOutcome>();

            // Check if any item requires the Shared Parameters File (not already bound and not an unbound SharedParameterElement)
            var spById = CollectSharedParameterElementsById(doc);
            var existingBindings = SnapshotExistingBindings(doc, spById);
            var unboundByGuid = new Dictionary<Guid, SharedParameterElement>();
            var unboundByName = new Dictionary<string, SharedParameterElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in spById)
            {
                if (existingBindings.ByDefId.ContainsKey(kv.Key)) continue;
                var sp = kv.Value;
                unboundByGuid[sp.GuidValue] = sp;
                string nm = sp.GetDefinition()?.Name ?? sp.Name;
                if (!string.IsNullOrWhiteSpace(nm) && !unboundByName.ContainsKey(nm))
                    unboundByName[nm] = sp;
            }

            bool needsFop = items.Any(it =>
            {
                if (TryFindExistingBinding(existingBindings, it.Guid, it.Name, out _)) return false;
                if (TryFindUnboundShared(unboundByGuid, unboundByName, it.Guid, it.Name, out _)) return false;
                return true;
            });

            Func<DefinitionFile?, string?, ManageProjectParametersResult> run = (defFile, effectivePath) =>
            {
                result.SharedParametersFile = effectivePath ?? app.SharedParametersFilename;
                string txName = HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, "Bind project parameters");

                using var tx = RevitTransactionHandle.Start(doc, txName);
                int succeeded = 0;

                foreach (var item in items)
                {
                    string label = !string.IsNullOrWhiteSpace(item.Name) ? item.Name! : (item.Guid ?? "<unnamed>");
                    bool merge = item.MergeCategories ?? req.MergeCategories;
                    string? requestedKind = NormalizeBindingKind(item.BindingKind ?? req.BindingKind ?? "instance");
                    if (requestedKind == null)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = label,
                            Guid = item.Guid,
                            Status = "failed",
                            Message = $"Invalid bindingKind '{item.BindingKind ?? req.BindingKind}'. Use 'instance' or 'type'."
                        });
                        continue;
                    }

                    var catSpecs = item.Categories ?? req.Categories;
                    var resolvedCats = ResolveCategories(doc, catSpecs, warnings);
                    if (resolvedCats.Count == 0)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = label,
                            Guid = item.Guid,
                            Status = "failed",
                            Message = "No valid bindable categories resolved from 'categories'."
                        });
                        continue;
                    }

                    // Case 1: Already bound in doc.ParameterBindings
                    if (TryFindExistingBinding(existingBindings, item.Guid, item.Name, out ExistingBindingEntry? existing) && existing != null)
                    {
                        if (!string.Equals(existing.BindingKind, requestedKind, StringComparison.OrdinalIgnoreCase))
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = existing.Definition.Name,
                                Guid = existing.Guid?.ToString(),
                                Status = "failed",
                                BindingKind = existing.BindingKind,
                                Message = $"Parameter '{existing.Definition.Name}' is already bound as '{existing.BindingKind}'. Changing Instance <-> Type is not allowed; use remove_binding(confirmDelete: true) first."
                            });
                            continue;
                        }

                        if (!merge)
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = existing.Definition.Name,
                                Guid = existing.Guid?.ToString(),
                                Status = "unchanged",
                                BindingKind = existing.BindingKind,
                                ParameterGroup = FormatParameterGroup(existing.Definition),
                                CategoryCount = existing.Binding.Categories.Size,
                                Message = "Already bound (mergeCategories=false)."
                            });
                            succeeded++;
                            continue;
                        }

                        var catSet = CopyCategorySet(app, existing.Binding.Categories, out var existingCatIds);
                        int added = 0;
                        foreach (Category c in resolvedCats)
                        {
                            if (existingCatIds.Add(c.Id.ToLongId()))
                            {
                                catSet.Insert(c);
                                added++;
                            }
                        }

                        bool groupChanged = !string.IsNullOrWhiteSpace(item.ParameterGroup ?? req.ParameterGroup);
                        if (added == 0 && !groupChanged && !item.VariesAcrossGroups.HasValue)
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = existing.Definition.Name,
                                Guid = existing.Guid?.ToString(),
                                Status = "unchanged",
                                BindingKind = existing.BindingKind,
                                ParameterGroup = FormatParameterGroup(existing.Definition),
                                CategoryCount = catSet.Size,
                                Message = "All requested categories are already bound."
                            });
                            succeeded++;
                            continue;
                        }

                        ElementBinding updatedBinding = existing.BindingKind == "instance"
                            ? (ElementBinding)app.Create.NewInstanceBinding(catSet)
                            : app.Create.NewTypeBinding(catSet);

                        bool reinserted = ReInsertBinding(doc, existing.Definition, updatedBinding, item.ParameterGroup ?? req.ParameterGroup);
                        if (!reinserted)
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = existing.Definition.Name,
                                Guid = existing.Guid?.ToString(),
                                Status = "failed",
                                Message = "Revit ParameterBindings.ReInsert returned false."
                            });
                            continue;
                        }

                        if (existing.BindingKind == "instance" && item.VariesAcrossGroups.HasValue && existing.Definition is InternalDefinition idef)
                        {
                            TrySetVariesAcrossGroups(doc, idef, item.VariesAcrossGroups.Value, warnings);
                        }

                        existing.Binding = updatedBinding;
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = existing.Definition.Name,
                            Guid = existing.Guid?.ToString(),
                            Status = "merged",
                            BindingKind = existing.BindingKind,
                            ParameterGroup = FormatParameterGroup(existing.Definition),
                            CategoryCount = catSet.Size,
                            AddedCategoryCount = added,
                            Message = $"Merged +{added} category(ies) into existing binding."
                        });
                        succeeded++;
                        continue;
                    }

                    // Case 2: Unbound SharedParameterElement already present in project (no FOP required)
                    Definition? targetDef = null;
                    Guid? targetGuid = null;
                    if (TryFindUnboundShared(unboundByGuid, unboundByName, item.Guid, item.Name, out SharedParameterElement? unboundSp) && unboundSp != null)
                    {
                        targetDef = unboundSp.GetDefinition();
                        targetGuid = unboundSp.GuidValue;
                    }
                    else
                    {
                        // Case 3: Look up in Shared Parameters File (read-only)
                        if (defFile == null)
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = label,
                                Guid = item.Guid,
                                Status = "failed",
                                Message = $"Parameter '{label}' is not in the project and Shared Parameters File could not be opened ('{effectivePath}')."
                            });
                            continue;
                        }

                        ExternalDefinition? extDef = FindInSharedFile(defFile, item.Guid, item.Name, item.GroupName ?? req.GroupName, out string? lookupError);
                        if (extDef == null)
                        {
                            outcomes.Add(new ProjectParameterActionOutcome
                            {
                                Name = label,
                                Guid = item.Guid,
                                Status = "failed",
                                Message = lookupError ?? $"Shared parameter '{label}' was not found in '{effectivePath}'."
                            });
                            continue;
                        }

                        targetDef = extDef;
                        targetGuid = extDef.GUID;
                    }

                    var newCatSet = app.Create.NewCategorySet();
                    foreach (Category c in resolvedCats) newCatSet.Insert(c);

                    ElementBinding newBinding = requestedKind == "instance"
                        ? (ElementBinding)app.Create.NewInstanceBinding(newCatSet)
                        : app.Create.NewTypeBinding(newCatSet);

                    bool inserted = InsertBinding(doc, targetDef, newBinding, item.ParameterGroup ?? req.ParameterGroup);
                    if (!inserted)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = targetDef.Name,
                            Guid = targetGuid?.ToString(),
                            Status = "failed",
                            Message = "Revit ParameterBindings.Insert returned false."
                        });
                        continue;
                    }

                    InternalDefinition? createdIdef = FindInternalDefinitionByName(doc, targetDef.Name);
                    if (requestedKind == "instance" && item.VariesAcrossGroups.HasValue && createdIdef != null)
                    {
                        TrySetVariesAcrossGroups(doc, createdIdef, item.VariesAcrossGroups.Value, warnings);
                    }

                    // Keep snapshot fresh for subsequent items in the same batch
                    if (createdIdef != null)
                    {
                        var entry = new ExistingBindingEntry
                        {
                            Definition = createdIdef,
                            Binding = newBinding,
                            BindingKind = requestedKind,
                            Guid = targetGuid
                        };
                        existingBindings.Add(entry, createdIdef.Id.ToLongId());
                    }

                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = targetDef.Name,
                        Guid = targetGuid?.ToString(),
                        Status = "bound",
                        BindingKind = requestedKind,
                        ParameterGroup = createdIdef != null ? FormatParameterGroup(createdIdef) : (item.ParameterGroup ?? req.ParameterGroup),
                        CategoryCount = newCatSet.Size,
                        AddedCategoryCount = newCatSet.Size,
                        Message = $"Bound as {requestedKind} parameter to {newCatSet.Size} category(ies)."
                    });
                    succeeded++;
                }

                if (succeeded > 0)
                {
                    tx.Commit();
                }
                else
                {
                    tx.RollBack();
                }

                result.Outcomes = outcomes;
                result.TotalCount = outcomes.Count;
                result.ReturnedCount = outcomes.Count;
                result.Warnings = warnings.Count > 0 ? warnings : null;
                result.Success = succeeded > 0 && outcomes.All(o => o.Status != "failed");
                result.Message = $"Processed {outcomes.Count} parameter(s): {succeeded} succeeded, {outcomes.Count - succeeded} failed.";
                if (!result.Success)
                {
                    var firstErr = outcomes.FirstOrDefault(o => o.Status == "failed")?.Message;
                    result.ErrorMessage = firstErr ?? "One or more parameters failed to bind.";
                }
                return result;
            };

            if (needsFop)
            {
                return WithSharedParameterFileReadOnly(app, req.SharedParametersFile, run);
            }

            return run(null, app.SharedParametersFilename);
        }

        // ------------------------------------------------------------------
        // 4. update_binding (no FOP needed; Instance <-> Type forbidden)
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult HandleUpdateBinding(
            Document doc,
            Application app,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            var items = BuildItemList(req);
            if (items.Count == 0)
            {
                return Fail(result, "Provide 'name'/'guid' or non-empty 'items[]' for 'update_binding'.");
            }

            var warnings = new List<WarningRecord>();
            var outcomes = new List<ProjectParameterActionOutcome>();
            var spById = CollectSharedParameterElementsById(doc);
            var existingBindings = SnapshotExistingBindings(doc, spById);

            string txName = HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, "Update project parameter bindings");
            using var tx = RevitTransactionHandle.Start(doc, txName);
            int succeeded = 0;

            foreach (var item in items)
            {
                string label = !string.IsNullOrWhiteSpace(item.Name) ? item.Name! : (item.Guid ?? "<unnamed>");
                if (!TryFindExistingBinding(existingBindings, item.Guid, item.Name, out ExistingBindingEntry? existing) || existing == null)
                {
                    outcomes.Add(new ProjectParameterActionOutcome
                    {
                        Name = label,
                        Guid = item.Guid,
                        Status = "failed",
                        Message = $"Project parameter binding '{label}' not found in Document.ParameterBindings."
                    });
                    continue;
                }

                // Strictly forbid Instance <-> Type changes (matches Revit UI; ReInsert would wipe stored values)
                string? requestedKindRaw = item.BindingKind ?? req.BindingKind;
                if (!string.IsNullOrWhiteSpace(requestedKindRaw))
                {
                    string? normKind = NormalizeBindingKind(requestedKindRaw!);
                    if (normKind == null || !string.Equals(normKind, existing.BindingKind, StringComparison.OrdinalIgnoreCase))
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = existing.Definition.Name,
                            Guid = existing.Guid?.ToString(),
                            Status = "failed",
                            BindingKind = existing.BindingKind,
                            Message = $"Changing bindingKind ('{existing.BindingKind}' -> '{requestedKindRaw}') is not allowed on an existing project parameter because Revit deletes stored values. Use remove_binding(confirmDelete: true) followed by bind."
                        });
                        continue;
                    }
                }

                var addSpecs = item.AddCategories ?? req.AddCategories;
                var removeSpecs = item.RemoveCategories ?? req.RemoveCategories;
                var setSpecs = item.SetCategories ?? req.SetCategories;
                string? targetGroup = item.ParameterGroup ?? req.ParameterGroup;
                bool? targetVaries = item.VariesAcrossGroups ?? req.VariesAcrossGroups;

                CategorySet newCatSet;
                int added = 0;
                int removed = 0;

                if (setSpecs != null && setSpecs.Count > 0)
                {
                    var oldIds = new HashSet<long>(existing.Binding.Categories.Cast<Category>().Where(c => c != null).Select(c => c.Id.ToLongId()));
                    var resolved = ResolveCategories(doc, setSpecs, warnings);
                    if (resolved.Count == 0)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = existing.Definition.Name,
                            Guid = existing.Guid?.ToString(),
                            Status = "failed",
                            Message = "No valid bindable categories resolved from 'setCategories'."
                        });
                        continue;
                    }
                    newCatSet = app.Create.NewCategorySet();
                    var newIds = new HashSet<long>();
                    foreach (Category c in resolved)
                    {
                        if (newIds.Add(c.Id.ToLongId()))
                        {
                            newCatSet.Insert(c);
                            if (!oldIds.Contains(c.Id.ToLongId())) added++;
                        }
                    }
                    removed = oldIds.Count(id => !newIds.Contains(id));
                }
                else
                {
                    var existingCats = existing.Binding.Categories.Cast<Category>().Where(c => c != null).ToList();
                    var removeIds = new HashSet<long>(
                        ResolveCategories(doc, removeSpecs, warnings).Select(c => c.Id.ToLongId()));
                    var addCats = ResolveCategories(doc, addSpecs, warnings);

                    newCatSet = app.Create.NewCategorySet();
                    var finalIds = new HashSet<long>();

                    foreach (Category c in existingCats)
                    {
                        long cid = c.Id.ToLongId();
                        if (removeIds.Contains(cid))
                        {
                            removed++;
                            continue;
                        }
                        if (finalIds.Add(cid))
                        {
                            newCatSet.Insert(c);
                        }
                    }

                    foreach (Category c in addCats)
                    {
                        long cid = c.Id.ToLongId();
                        if (finalIds.Add(cid))
                        {
                            newCatSet.Insert(c);
                            added++;
                        }
                    }

                    if (newCatSet.Size == 0)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = existing.Definition.Name,
                            Guid = existing.Guid?.ToString(),
                            Status = "failed",
                            Message = "Resulting CategorySet would be empty. Use remove_binding(confirmDelete: true) to delete a binding."
                        });
                        continue;
                    }
                }

                bool needsReinsert = added > 0 || removed > 0 || !string.IsNullOrWhiteSpace(targetGroup);
                if (needsReinsert)
                {
                    ElementBinding updatedBinding = existing.BindingKind == "instance"
                        ? (ElementBinding)app.Create.NewInstanceBinding(newCatSet)
                        : app.Create.NewTypeBinding(newCatSet);

                    bool reinserted = ReInsertBinding(doc, existing.Definition, updatedBinding, targetGroup);
                    if (!reinserted)
                    {
                        outcomes.Add(new ProjectParameterActionOutcome
                        {
                            Name = existing.Definition.Name,
                            Guid = existing.Guid?.ToString(),
                            Status = "failed",
                            Message = "Revit ParameterBindings.ReInsert returned false."
                        });
                        continue;
                    }
                    existing.Binding = updatedBinding;
                }

                bool variesUpdated = false;
                if (targetVaries.HasValue)
                {
                    if (existing.BindingKind != "instance")
                    {
                        warnings.Add(new WarningRecord
                        {
                            Severity = "Warning",
                            Message = $"Parameter '{existing.Definition.Name}' is a Type parameter; 'variesAcrossGroups' only applies to Instance parameters and was ignored."
                        });
                    }
                    else if (existing.Definition is InternalDefinition idef)
                    {
                        variesUpdated = TrySetVariesAcrossGroups(doc, idef, targetVaries.Value, warnings);
                    }
                }

                outcomes.Add(new ProjectParameterActionOutcome
                {
                    Name = existing.Definition.Name,
                    Guid = existing.Guid?.ToString(),
                    Status = (needsReinsert || variesUpdated) ? "updated" : "unchanged",
                    BindingKind = existing.BindingKind,
                    ParameterGroup = FormatParameterGroup(existing.Definition),
                    CategoryCount = newCatSet.Size,
                    AddedCategoryCount = added,
                    RemovedCategoryCount = removed,
                    Message = (needsReinsert || variesUpdated)
                        ? $"Updated binding (+{added}/-{removed} categories, total {newCatSet.Size})."
                        : "No changes required."
                });
                succeeded++;
            }

            if (succeeded > 0) tx.Commit(); else tx.RollBack();

            result.Outcomes = outcomes;
            result.TotalCount = outcomes.Count;
            result.ReturnedCount = outcomes.Count;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            result.Success = succeeded > 0 && outcomes.All(o => o.Status != "failed");
            result.Message = $"Updated {succeeded}/{outcomes.Count} parameter binding(s).";
            if (!result.Success)
            {
                result.ErrorMessage = outcomes.FirstOrDefault(o => o.Status == "failed")?.Message ?? "One or more binding updates failed.";
            }
            return result;
        }

        // ------------------------------------------------------------------
        // 5. remove_binding (requires confirmDelete: true)
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult HandleRemoveBinding(
            Document doc,
            ManageProjectParametersRequest req,
            ManageProjectParametersResult result)
        {
            if (!req.ConfirmDelete)
            {
                return Fail(result, "Removing a project parameter binding permanently deletes its stored values across the model. Pass confirmDelete: true to proceed.");
            }

            if (string.IsNullOrWhiteSpace(req.Name) && string.IsNullOrWhiteSpace(req.Guid))
            {
                return Fail(result, "Provide 'name' or 'guid' for 'remove_binding'.");
            }

            var spById = CollectSharedParameterElementsById(doc);
            var existingBindings = SnapshotExistingBindings(doc, spById);
            if (!TryFindExistingBinding(existingBindings, req.Guid, req.Name, out ExistingBindingEntry? existing) || existing == null)
            {
                return Fail(result, $"Project parameter binding '{req.Name ?? req.Guid}' not found.");
            }

            string txName = HumanFriendlyNaming.ResolveTransactionName(req.TransactionName, $"Remove parameter binding '{existing.Definition.Name}'");
            using var tx = RevitTransactionHandle.Start(doc, txName);
            bool removed = doc.ParameterBindings.Remove(existing.Definition);
            if (!removed)
            {
                tx.RollBack();
                return Fail(result, $"Revit ParameterBindings.Remove returned false for '{existing.Definition.Name}'.");
            }
            tx.Commit();

            result.Success = true;
            result.TotalCount = 1;
            result.ReturnedCount = 1;
            result.Outcomes = new List<ProjectParameterActionOutcome>
            {
                new ProjectParameterActionOutcome
                {
                    Name = existing.Definition.Name,
                    Guid = existing.Guid?.ToString(),
                    Status = "removed",
                    BindingKind = existing.BindingKind,
                    CategoryCount = 0,
                    RemovedCategoryCount = existing.Binding.Categories.Size,
                    Message = $"Removed project parameter binding '{existing.Definition.Name}'."
                }
            };
            result.Message = $"Removed project parameter binding '{existing.Definition.Name}'.";
            return result;
        }

        // ------------------------------------------------------------------
        // Cross-version helpers (Revit 2019–2027)
        // ------------------------------------------------------------------
        private static bool InsertBinding(Document doc, Definition def, ElementBinding binding, string? parameterGroup)
        {
#if REVIT_2024 || REVIT_2025 || REVIT_2026 || REVIT_2027
            ForgeTypeId groupId = ResolveGroupTypeId(parameterGroup) ?? GroupTypeId.Data;
            return doc.ParameterBindings.Insert(def, binding, groupId);
#else
            BuiltInParameterGroup group = ResolveBuiltInParameterGroup(parameterGroup) ?? BuiltInParameterGroup.PG_DATA;
            return doc.ParameterBindings.Insert(def, binding, group);
#endif
        }

        private static bool ReInsertBinding(Document doc, Definition def, ElementBinding binding, string? parameterGroup)
        {
#if REVIT_2024 || REVIT_2025 || REVIT_2026 || REVIT_2027
            ForgeTypeId groupId = !string.IsNullOrWhiteSpace(parameterGroup)
                ? (ResolveGroupTypeId(parameterGroup) ?? def.GetGroupTypeId())
                : def.GetGroupTypeId();
            return doc.ParameterBindings.ReInsert(def, binding, groupId);
#else
            BuiltInParameterGroup group = !string.IsNullOrWhiteSpace(parameterGroup)
                ? (ResolveBuiltInParameterGroup(parameterGroup) ?? def.ParameterGroup)
                : def.ParameterGroup;
            return doc.ParameterBindings.ReInsert(def, binding, group);
#endif
        }

        private static string? FormatParameterGroup(Definition def)
        {
#if REVIT_2024 || REVIT_2025 || REVIT_2026 || REVIT_2027
            ForgeTypeId? gid = def.GetGroupTypeId();
            if (gid == null || gid.Empty()) return null;
            if (GroupTypeIdToName.TryGetValue(gid.TypeId, out string? shortName))
                return shortName;
            return gid.TypeId;
#else
            return def.ParameterGroup.ToString();
#endif
        }

        private static string? FormatDataType(Definition def)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            return def.ParameterType.ToString();
#else
            return def.GetDataType()?.TypeId;
#endif
        }

#if REVIT_2024 || REVIT_2025 || REVIT_2026 || REVIT_2027
        private static readonly (Dictionary<string, ForgeTypeId> ByName, Dictionary<string, string> ByTypeId) GroupTypeIdMaps = BuildGroupTypeIdMaps();
        private static Dictionary<string, ForgeTypeId> NameToGroupTypeId => GroupTypeIdMaps.ByName;
        private static Dictionary<string, string> GroupTypeIdToName => GroupTypeIdMaps.ByTypeId;

        private static (Dictionary<string, ForgeTypeId> ByName, Dictionary<string, string> ByTypeId) BuildGroupTypeIdMaps()
        {
            var byName = new Dictionary<string, ForgeTypeId>(StringComparer.OrdinalIgnoreCase);
            var byTypeId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyInfo prop in typeof(GroupTypeId).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (prop.PropertyType != typeof(ForgeTypeId)) continue;
                if (prop.GetValue(null) is not ForgeTypeId fti || fti.Empty()) continue;
                byName[prop.Name] = fti;
                if (!byTypeId.ContainsKey(fti.TypeId))
                    byTypeId[fti.TypeId] = prop.Name;
            }
            return (byName, byTypeId);
        }

        private static ForgeTypeId? ResolveGroupTypeId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw!.Trim();
            if (NameToGroupTypeId.TryGetValue(s, out ForgeTypeId? direct)) return direct;

            // Accept full ForgeTypeId string
            if (s.IndexOf(':') > 0)
            {
                var custom = new ForgeTypeId(s);
                return custom.Empty() ? null : custom;
            }

            // Accept legacy BuiltInParameterGroup names like PG_IDENTITY_DATA -> IdentityData
            string normalized = s;
            if (normalized.StartsWith("PG_", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(3);
            normalized = normalized.Replace("_", string.Empty).Replace(" ", string.Empty);
            if (NameToGroupTypeId.TryGetValue(normalized, out ForgeTypeId? fromPg)) return fromPg;

            return null;
        }
#else
        private static BuiltInParameterGroup? ResolveBuiltInParameterGroup(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw!.Trim();
            if (Enum.TryParse(s, ignoreCase: true, out BuiltInParameterGroup parsed))
                return parsed;

            // Accept ForgeTypeId string like "autodesk.parameter.group:identityData-1.0.0"
            if (s.IndexOf(':') > 0)
            {
                int colon = s.IndexOf(':');
                int dash = s.IndexOf('-', colon + 1);
                s = dash > colon ? s.Substring(colon + 1, dash - colon - 1) : s.Substring(colon + 1);
            }

            string snake = ToUpperSnakeCase(s);
            string pgCandidate = snake.StartsWith("PG_", StringComparison.Ordinal) ? snake : "PG_" + snake;
            if (Enum.TryParse(pgCandidate, ignoreCase: true, out BuiltInParameterGroup fromShort))
                return fromShort;

            return null;
        }

        private static string ToUpperSnakeCase(string input)
        {
            var sb = new StringBuilder(input.Length + 8);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == ' ' || c == '-')
                {
                    sb.Append('_');
                    continue;
                }
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(input[i - 1]) && input[i - 1] != '_')
                {
                    sb.Append('_');
                }
                sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }
#endif

        // ------------------------------------------------------------------
        // Shared Parameters File (read-only guard) & lookup helpers
        // ------------------------------------------------------------------
        private static ManageProjectParametersResult WithSharedParameterFileReadOnly(
            Application app,
            string? overridePath,
            Func<DefinitionFile?, string?, ManageProjectParametersResult> body)
        {
            string? prevPath = app.SharedParametersFilename;
            bool changed = false;
            string effectivePath = !string.IsNullOrWhiteSpace(overridePath) ? overridePath!.Trim() : (prevPath ?? string.Empty);

            if (string.IsNullOrWhiteSpace(effectivePath))
            {
                return body(null, string.Empty);
            }

            if (!File.Exists(effectivePath))
            {
                return body(null, effectivePath);
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(overridePath) &&
                    !string.Equals(prevPath, effectivePath, StringComparison.OrdinalIgnoreCase))
                {
                    app.SharedParametersFilename = effectivePath;
                    changed = true;
                }

                DefinitionFile? defFile = app.OpenSharedParameterFile();
                return body(defFile, effectivePath);
            }
            finally
            {
                if (changed)
                {
                    try { app.SharedParametersFilename = prevPath ?? string.Empty; } catch { }
                }
            }
        }

        private static ExternalDefinition? FindInSharedFile(
            DefinitionFile defFile,
            string? guidStr,
            string? name,
            string? groupName,
            out string? error)
        {
            error = null;
            Guid? targetGuid = TryParseGuid(guidStr);
            var matches = new List<ExternalDefinition>();

            foreach (DefinitionGroup g in defFile.Groups)
            {
                if (!string.IsNullOrWhiteSpace(groupName) &&
                    !string.Equals(g.Name, groupName!.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (Definition d in g.Definitions)
                {
                    if (d is not ExternalDefinition ed) continue;
                    if (targetGuid.HasValue)
                    {
                        if (ed.GUID == targetGuid.Value) return ed;
                    }
                    else if (!string.IsNullOrWhiteSpace(name) &&
                             string.Equals(ed.Name, name!.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(ed);
                    }
                }
            }

            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                error = $"Multiple shared parameters named '{name}' found in FOP ({matches.Count} matches). Disambiguate with 'guid' or 'groupName'.";
            }
            return null;
        }

        // ------------------------------------------------------------------
        // Category & binding lookup helpers
        // ------------------------------------------------------------------
        private static List<Category> ResolveCategories(Document doc, List<string>? specs, List<WarningRecord> warnings)
        {
            var result = new List<Category>();
            if (specs == null || specs.Count == 0) return result;

            var seen = new HashSet<long>();
            foreach (string raw in specs)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string s = raw.Trim();

                if (string.Equals(s, "all_model", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Category c in doc.Settings.Categories)
                    {
                        if (c != null && c.AllowsBoundParameters && c.CategoryType == CategoryType.Model && seen.Add(c.Id.ToLongId()))
                            result.Add(c);
                    }
                    continue;
                }

                Category? cat = TryResolveBindableCategory(doc, s);
                if (cat == null)
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"Category '{s}' was not found or does not allow bound parameters (AllowsBoundParameters=false) — skipped."
                    });
                    continue;
                }

                if (seen.Add(cat.Id.ToLongId()))
                {
                    result.Add(cat);
                }
            }

            return result;
        }

        private static Category? TryResolveBindableCategory(Document doc, string spec)
        {
            string s = spec.Trim();

            // 1. Numeric ID (e.g. "-2000011")
            if (long.TryParse(s, out long rawId))
            {
                var bic = (BuiltInCategory)rawId;
                if (Enum.IsDefined(typeof(BuiltInCategory), bic))
                {
                    Category? c = Category.GetCategory(doc, bic);
                    if (c != null && c.AllowsBoundParameters) return c;
                }
            }

            // 2. BuiltInCategory enum name ("OST_Walls" or "Walls" -> "OST_Walls")
            if (Enum.TryParse(s, ignoreCase: true, out BuiltInCategory exactBic))
            {
                Category? c = Category.GetCategory(doc, exactBic);
                if (c != null && c.AllowsBoundParameters) return c;
            }
            if (!s.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse("OST_" + s.Replace(" ", string.Empty), ignoreCase: true, out BuiltInCategory prefixedBic))
            {
                Category? c = Category.GetCategory(doc, prefixedBic);
                if (c != null && c.AllowsBoundParameters) return c;
            }

            // 3. Localized category name in doc.Settings.Categories
            foreach (Category c in doc.Settings.Categories)
            {
                if (c == null || !c.AllowsBoundParameters) continue;
                if (string.Equals(c.Name, s, StringComparison.OrdinalIgnoreCase))
                    return c;
            }

            return null;
        }

        private static ProjectCategoryRef ToCategoryRef(Category c)
        {
            long rawId = c.Id.ToLongId();
            var bic = (BuiltInCategory)rawId;
            string? bicName = Enum.IsDefined(typeof(BuiltInCategory), bic) ? bic.ToString() : null;
            return new ProjectCategoryRef
            {
                CategoryId = rawId,
                Name = c.Name ?? string.Empty,
                BuiltInCategory = bicName
            };
        }

        private static Dictionary<long, SharedParameterElement> CollectSharedParameterElementsById(Document doc)
        {
            var dict = new Dictionary<long, SharedParameterElement>();
            foreach (SharedParameterElement sp in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>())
            {
                dict[sp.Id.ToLongId()] = sp;
            }
            return dict;
        }

        private static HashSet<Guid> CollectBoundSharedGuids(Document doc, Dictionary<long, SharedParameterElement> spById)
        {
            var bound = new HashSet<Guid>();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is InternalDefinition idef && spById.TryGetValue(idef.Id.ToLongId(), out var sp))
                    bound.Add(sp.GuidValue);
            }
            return bound;
        }

        private sealed class ExistingBindingEntry
        {
            public Definition Definition { get; set; } = null!;
            public ElementBinding Binding { get; set; } = null!;
            public string BindingKind { get; set; } = string.Empty;
            public Guid? Guid { get; set; }
        }

        private sealed class ExistingBindingsSnapshot
        {
            public Dictionary<long, ExistingBindingEntry> ByDefId { get; } = new Dictionary<long, ExistingBindingEntry>();
            public Dictionary<Guid, ExistingBindingEntry> ByGuid { get; } = new Dictionary<Guid, ExistingBindingEntry>();
            public Dictionary<string, ExistingBindingEntry> ByName { get; } = new Dictionary<string, ExistingBindingEntry>(StringComparer.OrdinalIgnoreCase);

            public void Add(ExistingBindingEntry entry, long defId)
            {
                if (defId > 0) ByDefId[defId] = entry;
                if (entry.Guid.HasValue) ByGuid[entry.Guid.Value] = entry;
                if (!string.IsNullOrWhiteSpace(entry.Definition.Name) && !ByName.ContainsKey(entry.Definition.Name))
                    ByName[entry.Definition.Name] = entry;
            }
        }

        private static ExistingBindingsSnapshot SnapshotExistingBindings(Document doc, Dictionary<long, SharedParameterElement> spById)
        {
            var snap = new ExistingBindingsSnapshot();
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is not Definition def || iter.Current is not ElementBinding b) continue;
                long defId = def is InternalDefinition idef ? idef.Id.ToLongId() : -1L;
                spById.TryGetValue(defId, out var sp);
                var entry = new ExistingBindingEntry
                {
                    Definition = def,
                    Binding = b,
                    BindingKind = b is InstanceBinding ? "instance" : "type",
                    Guid = sp?.GuidValue
                };
                snap.Add(entry, defId);
            }
            return snap;
        }

        private static bool TryFindExistingBinding(ExistingBindingsSnapshot snap, string? guidStr, string? name, out ExistingBindingEntry? entry)
        {
            Guid? g = TryParseGuid(guidStr);
            if (g.HasValue && snap.ByGuid.TryGetValue(g.Value, out entry)) return true;
            if (!string.IsNullOrWhiteSpace(name) && snap.ByName.TryGetValue(name!.Trim(), out entry)) return true;
            entry = null;
            return false;
        }

        private static bool TryFindUnboundShared(
            Dictionary<Guid, SharedParameterElement> byGuid,
            Dictionary<string, SharedParameterElement> byName,
            string? guidStr,
            string? name,
            out SharedParameterElement? sp)
        {
            Guid? g = TryParseGuid(guidStr);
            if (g.HasValue && byGuid.TryGetValue(g.Value, out sp)) return true;
            if (!string.IsNullOrWhiteSpace(name) && byName.TryGetValue(name!.Trim(), out sp)) return true;
            sp = null;
            return false;
        }

        private static InternalDefinition? FindInternalDefinitionByName(Document doc, string name)
        {
            var iter = doc.ParameterBindings.ForwardIterator();
            iter.Reset();
            while (iter.MoveNext())
            {
                if (iter.Key is InternalDefinition idef &&
                    string.Equals(idef.Name, name, StringComparison.OrdinalIgnoreCase))
                    return idef;
            }
            return null;
        }

        private static CategorySet CopyCategorySet(Application app, CategorySet source, out HashSet<long> ids)
        {
            var copy = app.Create.NewCategorySet();
            ids = new HashSet<long>();
            foreach (Category c in source)
            {
                if (c != null && ids.Add(c.Id.ToLongId()))
                    copy.Insert(c);
            }
            return copy;
        }

        private static bool TrySetVariesAcrossGroups(Document doc, InternalDefinition idef, bool value, List<WarningRecord> warnings)
        {
            try
            {
                if (idef.VariesAcrossGroups == value) return false;
                idef.SetAllowVaryBetweenGroups(doc, value);
                return true;
            }
            catch (Exception ex)
            {
                warnings.Add(new WarningRecord
                {
                    Severity = "Warning",
                    Message = $"Could not set VariesAcrossGroups={value} on '{idef.Name}': {ex.Message}"
                });
                return false;
            }
        }

        private static List<ProjectParameterBindingItem> BuildItemList(ManageProjectParametersRequest req)
        {
            if (req.Items != null && req.Items.Count > 0) return req.Items;
            if (!string.IsNullOrWhiteSpace(req.Name) || !string.IsNullOrWhiteSpace(req.Guid))
            {
                return new List<ProjectParameterBindingItem>
                {
                    new ProjectParameterBindingItem
                    {
                        Name = req.Name,
                        Guid = req.Guid,
                        GroupName = req.GroupName,
                        BindingKind = req.BindingKind,
                        Categories = req.Categories,
                        AddCategories = req.AddCategories,
                        RemoveCategories = req.RemoveCategories,
                        SetCategories = req.SetCategories,
                        ParameterGroup = req.ParameterGroup,
                        VariesAcrossGroups = req.VariesAcrossGroups,
                        MergeCategories = req.MergeCategories
                    }
                };
            }
            return new List<ProjectParameterBindingItem>();
        }

        private static string? NormalizeBindingKind(string raw)
        {
            string s = raw.Trim().ToLowerInvariant();
            if (s == "instance" || s == "экземпляр") return "instance";
            if (s == "type" || s == "тип") return "type";
            return null;
        }

        private static Guid? TryParseGuid(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Guid.TryParse(raw!.Trim(), out Guid g) ? g : null;
        }

        private static bool MatchesFilter(string value, string filter)
        {
            if (string.IsNullOrEmpty(value)) return false;
            string f = filter.Trim();
            if (f.Contains("*"))
            {
                string pattern = "^" + System.Text.RegularExpressions.Regex.Escape(f).Replace("\\*", ".*") + "$";
                return System.Text.RegularExpressions.Regex.IsMatch(value, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            return value.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ManageProjectParametersResult Fail(ManageProjectParametersResult result, string message)
        {
            result.Success = false;
            result.ErrorMessage = message;
            return result;
        }
    }
}
