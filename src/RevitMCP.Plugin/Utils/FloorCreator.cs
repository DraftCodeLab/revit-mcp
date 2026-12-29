using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace RevitMCP.Plugin.Utils
{
    /// <summary>
    /// Multi-version Floor creation utility compatible with Revit 2019 through 2027+.
    /// Handles the API transition between doc.Create.NewFloor (Revit 2019-2021) and Floor.Create (Revit 2022+).
    /// </summary>
    public static class FloorCreator
    {
        public static Floor CreateFloor(Document doc, IList<CurveLoop> profileLoops, ElementId floorTypeId, ElementId levelId, bool isStructural)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (profileLoops == null || profileLoops.Count == 0) throw new ArgumentException("Profile loops cannot be empty.", nameof(profileLoops));

            Floor? floor;
#if REVIT_2022_OR_GREATER
            floor = Floor.Create(doc, profileLoops, floorTypeId, levelId);
#else
            var floorType = doc.GetElement(floorTypeId) as FloorType;
            var level = doc.GetElement(levelId) as Level;

            var curveArray = new CurveArray();
            foreach (Curve c in profileLoops[0])
            {
                curveArray.Append(c);
            }

            floor = doc.Create.NewFloor(curveArray, floorType!, level!, isStructural);
#endif

            if (floor == null)
            {
                throw new InvalidOperationException("Failed to create Floor on this Revit version.");
            }

            var structuralParam = floor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
            if (structuralParam != null && !structuralParam.IsReadOnly)
            {
                structuralParam.Set(isStructural ? 1 : 0);
            }

            return floor;
        }
    }
}
