using System;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Pure 3D camera orientation math (Revit-free, unit-testable) guaranteeing
    /// orthonormal Forward and Up vectors for Revit ViewOrientation3D.
    /// </summary>
    public static class View3DMath
    {
        public readonly struct CameraOrientation
        {
            public double EyeX { get; }
            public double EyeY { get; }
            public double EyeZ { get; }
            public double ForwardX { get; }
            public double ForwardY { get; }
            public double ForwardZ { get; }
            public double UpX { get; }
            public double UpY { get; }
            public double UpZ { get; }

            public CameraOrientation(
                double eyeX, double eyeY, double eyeZ,
                double forwardX, double forwardY, double forwardZ,
                double upX, double upY, double upZ)
            {
                EyeX = eyeX; EyeY = eyeY; EyeZ = eyeZ;
                ForwardX = forwardX; ForwardY = forwardY; ForwardZ = forwardZ;
                UpX = upX; UpY = upY; UpZ = upZ;
            }
        }

        public static CameraOrientation BuildFromEyeAndTarget(
            double eyeX, double eyeY, double eyeZ,
            double targetX, double targetY, double targetZ,
            double? upX = null, double? upY = null, double? upZ = null)
        {
            double fx = targetX - eyeX;
            double fy = targetY - eyeY;
            double fz = targetZ - eyeZ;
            double fLen = Math.Sqrt(fx * fx + fy * fy + fz * fz);
            if (fLen < 1e-6)
            {
                throw new ArgumentException("eyeMm and targetMm must not be identical.");
            }

            fx /= fLen;
            fy /= fLen;
            fz /= fLen;

            double ux = upX ?? 0.0;
            double uy = upY ?? 0.0;
            double uz = upZ ?? 1.0;
            double uLen = Math.Sqrt(ux * ux + uy * uy + uz * uz);
            if (uLen < 1e-6)
            {
                ux = 0.0; uy = 0.0; uz = 1.0;
            }
            else
            {
                ux /= uLen; uy /= uLen; uz /= uLen;
            }

            // If forward is nearly parallel to up (e.g. top/bottom view), switch reference up to +Y
            double dot = fx * ux + fy * uy + fz * uz;
            if (Math.Abs(dot) > 0.999)
            {
                ux = 0.0; uy = 1.0; uz = 0.0;
                dot = fx * ux + fy * uy + fz * uz;
                if (Math.Abs(dot) > 0.999)
                {
                    ux = 1.0; uy = 0.0; uz = 0.0;
                }
            }

            // right = normalize(forward x up)
            double rx = fy * uz - fz * uy;
            double ry = fz * ux - fx * uz;
            double rz = fx * uy - fy * ux;
            double rLen = Math.Sqrt(rx * rx + ry * ry + rz * rz);
            rx /= rLen; ry /= rLen; rz /= rLen;

            // trueUp = normalize(right x forward) -> strictly perpendicular to forward
            double tux = ry * fz - rz * fy;
            double tuy = rz * fx - rx * fz;
            double tuz = rx * fy - ry * fx;
            double tuLen = Math.Sqrt(tux * tux + tuy * tuy + tuz * tuz);
            tux /= tuLen; tuy /= tuLen; tuz /= tuLen;

            return new CameraOrientation(eyeX, eyeY, eyeZ, fx, fy, fz, tux, tuy, tuz);
        }

        public static CameraOrientation BuildFromPreset(
            string preset,
            double centerX, double centerY, double centerZ,
            double spanMm)
        {
            string key = (preset ?? "iso_ne").Trim().ToLowerInvariant();
            double dx, dy, dz;
            double? upX = null, upY = null, upZ = null;

            switch (key)
            {
                case "iso_ne":
                case "ne":
                case "isometric":
                    dx = 1.0; dy = 1.0; dz = 0.8;
                    break;
                case "iso_nw":
                case "nw":
                    dx = -1.0; dy = 1.0; dz = 0.8;
                    break;
                case "iso_se":
                case "se":
                    dx = 1.0; dy = -1.0; dz = 0.8;
                    break;
                case "iso_sw":
                case "sw":
                    dx = -1.0; dy = -1.0; dz = 0.8;
                    break;
                case "front":
                case "south":
                    dx = 0.0; dy = -1.0; dz = 0.0;
                    break;
                case "back":
                case "north":
                    dx = 0.0; dy = 1.0; dz = 0.0;
                    break;
                case "left":
                case "west":
                    dx = -1.0; dy = 0.0; dz = 0.0;
                    break;
                case "right":
                case "east":
                    dx = 1.0; dy = 0.0; dz = 0.0;
                    break;
                case "top":
                    dx = 0.0; dy = 0.0; dz = 1.0;
                    upX = 0.0; upY = 1.0; upZ = 0.0;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown cameraPreset '{preset}'. Supported: iso_ne, iso_nw, iso_se, iso_sw, front, back, left, right, top.");
            }

            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double dist = Math.Max(spanMm * 1.6, 5000.0);
            double eyeX = centerX + (dx / len) * dist;
            double eyeY = centerY + (dy / len) * dist;
            double eyeZ = centerZ + (dz / len) * dist;

            return BuildFromEyeAndTarget(eyeX, eyeY, eyeZ, centerX, centerY, centerZ, upX, upY, upZ);
        }
    }
}
