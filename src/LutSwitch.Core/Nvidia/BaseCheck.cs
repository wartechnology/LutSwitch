namespace LutSwitch.Core.Nvidia;

/// <summary>Résultat de la relecture NVAPI après application d'une base.</summary>
public sealed record BaseCheck(bool Active, bool MatrixMatches, double MaxMatrixError, string Detail)
{
    public bool Ok => Active && MatrixMatches;

    public static BaseCheck Compare(CscState state, NvBase expected, double tolerance = 2e-4)
    {
        if (!state.IsActive)
            return new(false, false, double.NaN, $"pipeline NVIDIA NEUTRE ({state}) : aucune correction appliquée");
        if (state.Matrix1 == null)
            return new(true, false, double.NaN, $"pipeline actif mais sans matrice 1 ({state})");
        double err = 0;
        for (int i = 0; i < 12; i++) err = Math.Max(err, Math.Abs(state.Matrix1[i] - expected.Matrix[i]));
        bool ok = err <= tolerance;
        return new(true, ok, err, ok
            ? $"base active, matrice relue identique (écart max {err:0.0e0})"
            : $"pipeline actif mais matrice différente de la base voulue (écart max {err:0.0000}) : un autre logiciel l'a peut-être modifiée");
    }
}
