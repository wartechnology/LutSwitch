using LutSwitch.Core.Localization;

namespace LutSwitch.Core.Nvidia;

/// <summary>Résultat de la relecture NVAPI après application d'une base.</summary>
public sealed record BaseCheck(bool Active, bool MatrixMatches, double MaxMatrixError, string Detail)
{
    public bool Ok => Active && MatrixMatches;

    public static BaseCheck Compare(CscState state, NvBase expected, double tolerance = 2e-4)
    {
        if (!state.IsActive)
            return new(false, false, double.NaN, Loc.Pick($"pipeline NVIDIA NEUTRE ({state}) : aucune correction appliquée", $"NVIDIA pipeline NEUTRAL ({state}): no correction applied"));
        if (state.Matrix1 == null)
            return new(true, false, double.NaN, Loc.Pick($"pipeline actif mais sans matrice 1 ({state})", $"pipeline active but without matrix 1 ({state})"));
        double err = 0;
        for (int i = 0; i < 12; i++) err = Math.Max(err, Math.Abs(state.Matrix1[i] - expected.Matrix[i]));
        bool ok = err <= tolerance;
        return new(true, ok, err, ok
            ? Loc.Pick($"base active, matrice relue identique (écart max {err:0.0e0})", $"base active, matrix read back identical (max error {err:0.0e0})")
            : Loc.Pick($"pipeline actif mais matrice différente de la base voulue (écart max {err:0.0000}) : un autre logiciel l'a peut-être modifiée", $"pipeline active but the matrix differs from the wanted base (max error {err:0.0000}): another program may have changed it"));
    }
}
