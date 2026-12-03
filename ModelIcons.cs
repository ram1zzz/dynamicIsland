using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DynamicIsland;

// Значки моделей Claude: цветной квадратик с векторной картинкой.
// Рисуются кодом, поэтому чёткие при любом масштабе экрана
public static class ModelIcons
{
    private record Look(string Geometry, Color From, Color To, bool Facets);

    // Картинки в координатах 24×24
    private const string Lightning = "M13,2 L4,14 L11,14 L10,22 L20,9 L13,9 Z";
    private const string Sparkle =
        "M12,2 C12.6,7.5 16.5,11.4 22,12 C16.5,12.6 12.6,16.5 12,22 C11.4,16.5 7.5,12.6 2,12 C7.5,11.4 11.4,7.5 12,2 Z";
    private const string Gem = "M7,3 L17,3 L22,9 L12,21 L2,9 Z";
    private const string GemFacets = "M2,9 L22,9 M9,3 L12,9 L15,3 M7,3 L12,21 M17,3 L12,21";

    private static Look LookFor(string modelId) => modelId switch
    {
        // Haiku — молния: быстрая
        "claude-haiku-5-5" => new(Lightning, Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0xFF, 0x8A, 0x00), false),
        // Sonnet — искра: сбалансированная
        "claude-sonnet-5-5" => new(Sparkle, Color.FromRgb(0x3D, 0xE0, 0xC8), Color.FromRgb(0x2F, 0x80, 0xED), false),
        // Opus — кристалл: самая умная
        _ => new(Gem, Color.FromRgb(0xB0, 0x6A, 0xFF), Color.FromRgb(0xFF, 0x5E, 0xA8), true),
    };

    // Значок размером size×size: картинка в цвете модели на её же полупрозрачном фоне
    public static FrameworkElement Create(string modelId, double size)
    {
        var look = LookFor(modelId);

        var gradient = new LinearGradientBrush(look.From, look.To, new Point(0, 0), new Point(1, 1));
        gradient.Freeze();

        var background = new LinearGradientBrush(
            Color.FromArgb(0x40, look.From.R, look.From.G, look.From.B),
            Color.FromArgb(0x26, look.To.R, look.To.G, look.To.B),
            new Point(0, 0), new Point(1, 1));
        background.Freeze();

        var picture = new Grid { Width = 24, Height = 24 };
        picture.Children.Add(new Path
        {
            Data = Geometry.Parse(look.Geometry),
            Fill = gradient,
            Stretch = Stretch.None
        });

        // Грани кристалла — тонкие светлые линии поверх
        if (look.Facets)
        {
            picture.Children.Add(new Path
            {
                Data = Geometry.Parse(GemFacets),
                Stroke = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.3),
            Background = background,
            // Картинка занимает ~65% квадратика
            Child = new Viewbox { Child = picture, Margin = new Thickness(size * 0.17) }
        };
    }

    // Только картинка, без фона — для маленького значка на кнопке
    public static FrameworkElement CreateGlyph(string modelId, double size)
    {
        var look = LookFor(modelId);
        var gradient = new LinearGradientBrush(look.From, look.To, new Point(0, 0), new Point(1, 1));
        gradient.Freeze();

        var picture = new Grid { Width = 24, Height = 24 };
        picture.Children.Add(new Path { Data = Geometry.Parse(look.Geometry), Fill = gradient });

        return new Viewbox { Child = picture, Width = size, Height = size };
    }
}
