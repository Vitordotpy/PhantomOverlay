namespace PhantomOverlay.Space;

/// <summary>Retângulo (sem depender da interface).</summary>
public readonly record struct LayoutRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double Area => W * H;
    public bool Contains(double px, double py) => px >= X && py >= Y && px < X + W && py < Y + H;
    public LayoutRect Deflate(double l, double t, double r, double b)
        => new(X + l, Y + t, Math.Max(0, W - l - r), Math.Max(0, H - t - b));
}

/// <summary>
/// Treemap "squarified" (Bruls, Huizing e van Wijk, 2000): divide um retângulo em retângulos de área proporcional
/// aos valores, montando faixas ao longo do lado menor e só fechando a faixa quando incluir o próximo item pioraria
/// a pior proporção (lado maior / lado menor) da faixa. Os valores devem vir do maior para o menor.
/// </summary>
public static class SquarifiedLayout
{
    /// <summary>Calcula os retângulos de <paramref name="values"/> (positivos, ordem decrescente) dentro de <paramref name="bounds"/>.</summary>
    public static void Layout(ReadOnlySpan<double> values, LayoutRect bounds, Span<LayoutRect> output)
    {
        int n = values.Length;
        if (output.Length < n) throw new ArgumentException("output menor que values");
        double total = 0;
        for (int i = 0; i < n; i++) total += Math.Max(0, values[i]);
        if (n == 0) return;
        if (total <= 0 || bounds.W <= 0 || bounds.H <= 0)
        {
            for (int i = 0; i < n; i++) output[i] = new LayoutRect(bounds.X, bounds.Y, 0, 0);
            return;
        }

        double scale = bounds.W * bounds.H / total; // valor → área
        double x = bounds.X, y = bounds.Y, w = bounds.W, h = bounds.H;
        int start = 0;
        while (start < n)
        {
            double side = Math.Min(w, h);
            if (side <= 0)
            {
                for (int i = start; i < n; i++) output[i] = new LayoutRect(x, y, 0, 0);
                return;
            }

            // Cresce a faixa enquanto a pior proporção não piorar.
            double a0 = Math.Max(0, values[start]) * scale;
            double sum = a0, min = a0, max = a0;
            double worst = Worst(sum, min, max, side);
            int end = start + 1;
            while (end < n)
            {
                double a = Math.Max(0, values[end]) * scale;
                double nSum = sum + a, nMin = Math.Min(min, a), nMax = Math.Max(max, a);
                double nWorst = Worst(nSum, nMin, nMax, side);
                if (nWorst > worst) break;
                sum = nSum; min = nMin; max = nMax; worst = nWorst;
                end++;
            }

            bool last = end >= n;
            double thick = sum / side;
            if (last || thick > (w >= h ? w : h)) thick = w >= h ? w : h; // última faixa ocupa o resto (sem sobra de arredondamento)

            if (w >= h)
            {
                // Lado menor é a altura: a faixa é uma coluna à esquerda.
                double cy = y;
                for (int i = start; i < end; i++)
                {
                    double hi = i == end - 1 ? (y + h) - cy : (sum > 0 ? Math.Max(0, values[i]) * scale / sum * h : 0);
                    output[i] = new LayoutRect(x, cy, thick, Math.Max(0, hi));
                    cy += hi;
                }
                x += thick; w -= thick;
            }
            else
            {
                // Lado menor é a largura: a faixa é uma linha no topo.
                double cx = x;
                for (int i = start; i < end; i++)
                {
                    double wi = i == end - 1 ? (x + w) - cx : (sum > 0 ? Math.Max(0, values[i]) * scale / sum * w : 0);
                    output[i] = new LayoutRect(cx, y, Math.Max(0, wi), thick);
                    cx += wi;
                }
                y += thick; h -= thick;
            }
            if (w < 0) w = 0;
            if (h < 0) h = 0;
            start = end;
        }
    }

    // Pior proporção da faixa com soma s (área), menor/maior área min/max, ao longo de um lado de comprimento side.
    private static double Worst(double s, double min, double max, double side)
    {
        if (s <= 0 || min <= 0) return double.PositiveInfinity;
        double s2 = s * s, w2 = side * side;
        return Math.Max(w2 * max / s2, s2 / (w2 * min));
    }
}
