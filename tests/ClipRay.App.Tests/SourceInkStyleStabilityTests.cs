using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

public static class SourceInkStyleStabilityTests
{
    public static void Run(string output)
    {
        Directory.CreateDirectory(output);
        var evidence=new List<object>();
        using(var source=Draw([("A university student submitted her research paper",20f,
            FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var clean=SourceVisualStyleEstimator.Estimate(source,line,[line],Color.White);
            using(var graphics=Graphics.FromImage(source))
            using(var font=new Font("Segoe UI",16,FontStyle.Regular,GraphicsUnit.Pixel))
                graphics.DrawString("account",font,Brushes.Black,20,35,StringFormat.GenericTypographic);
            var padded=line with {Bounds=new PixelRect(line.Bounds.Left,34,line.Bounds.Width,
                line.Bounds.Bottom-34)};
            var observed=SourceVisualStyleEstimator.Estimate(source,padded,[padded],Color.White);
            Check(Math.Abs(observed.GlyphHeightPixels-clean.GlyphHeightPixels)<=2,
                "Padding across another baseline inflated a body line's source glyph height.");
            evidence.Add(new{Case="overlapping-account-baseline",Clean=clean,Observed=observed});
        }
        // OCR can add/remove word boxes between frames while the source pixels
        // stay identical. Optional segmentation must not change typography.
        using(var source=Draw([("Typography",28f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var withWords=SourceVisualStyleEstimator.Estimate(source,line,[line],Color.White);
            var withoutWords=SourceVisualStyleEstimator.Estimate(source,
                line with { Words=[] },[line],Color.White);
            Check(Math.Abs(withWords.GlyphHeightPixels-withoutWords.GlyphHeightPixels)<.01,
                "Optional OCR word boxes changed the actual source ink height.");
            Check(Math.Abs(withWords.EstimatedFontSizePixels!.Value-withoutWords.EstimatedFontSizePixels!.Value)<1,
                "Optional OCR word boxes changed the source font size.");
            Check(withWords.BaselineOffsetPixels is > 0 && withoutWords.BaselineOffsetPixels is > 0,
                "Measured source ink lost its first-line baseline evidence.");
            var metrics=TranslationTextLayoutPolicy.MeasureSourceMetrics(line.Text,
                withWords.FontCategory,withWords.FontWeight);
            Check(Math.Abs(withWords.EstimatedFontSizePixels.Value*metrics.InkHeightPerEm
                    -withWords.GlyphHeightPixels)<.01,
                "Source font size does not reconstruct the measured WPF glyph height.");
            evidence.Add(new{Case="optional-word-boxes",WithWords=withWords,WithoutWords=withoutWords});
        }
        using(var small=Draw([("Zoom",18f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var smallLine))
        using(var large=Draw([("Zoom",36f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var largeLine))
        {
            var smallStyle=SourceVisualStyleEstimator.Estimate(small,smallLine,[smallLine],Color.White);
            var largeStyle=SourceVisualStyleEstimator.Estimate(large,largeLine,[largeLine],Color.White);
            var ratio=largeStyle.EstimatedFontSizePixels!.Value/smallStyle.EstimatedFontSizePixels!.Value;
            Check(ratio is > 1.8 and < 2.2,
                $"A real 2x source zoom was frozen or confused with OCR segmentation. Ratio={ratio:F3}; "
                + $"smallGlyph={smallStyle.GlyphHeightPixels}, smallSize={smallStyle.EstimatedFontSizePixels}, smallWeight={smallStyle.FontWeight}; "
                + $"largeGlyph={largeStyle.GlyphHeightPixels}, largeSize={largeStyle.EstimatedFontSizePixels}, largeWeight={largeStyle.FontWeight}.");
            evidence.Add(new{Case="real-source-zoom",Ratio=ratio,Small=smallStyle,Large=largeStyle});
        }
        using(var source=Draw([("No",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("account",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("is",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("required",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("for",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("offline",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("features.",24f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var region=VisualTextRegionBuilder.Build([line],source).Single();
            var styles=Words(source,line);
            Check(styles.All(style=>Near(style.ForegroundColor,Color.FromArgb(45,45,45),20)),
                "Antialiasing changed black ink into gray or inverted foreground/background.");
            Check(styles.All(style=>style.FontWeight==SourceFontWeight.Normal),
                "Dense individual glyphs fabricated bold styling in a normal-weight sentence. "
                + string.Join("; ",line.Words.Zip(styles,(word,style)=>
                    $"{word.Text}: glyph={style.GlyphHeightPixels}, size={style.EstimatedFontSizePixels}, weight={style.FontWeight}")));
            Check(region.SourceStyleSpans.Count==0,"A uniform line fabricated word-level style spans.");
            Check(styles.Max(style=>style.EstimatedFontSizePixels!.Value)
                /styles.Min(style=>style.EstimatedFontSizePixels!.Value)<1.2,
                "Normal ascender/descender variation fabricated mixed font sizes.");
            source.Save(Path.Combine(output,"uniform-ink-source.png"));
            evidence.Add(new{Case="uniform",Styles=styles});
        }
        var gray=Color.FromArgb(174,174,174);
        using(var source=Draw([("reading",24f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("notes",24f,FontStyle.Regular,Color.Red)],out var line))
        {
            var word=line.Words[0];
            var full=SourceVisualStyleEstimator.EstimateWordStyle(source,new(word.Text,word.Bounds,[word]),
                [line],Color.White,line);
            var right=(int)Math.Ceiling(word.Bounds.Right)-1;
            while(right>word.Bounds.Left && Enumerable.Range((int)word.Bounds.Top,(int)word.Bounds.Height)
                .All(y=>source.GetPixel(right,y).ToArgb()==Color.White.ToArgb())) right--;
            var clipped=word with {Bounds=new(word.Bounds.Left,word.Bounds.Top,
                right-word.Bounds.Left-2,word.Bounds.Height)};
            var observed=SourceVisualStyleEstimator.EstimateWordStyle(source,
                new(clipped.Text,clipped.Bounds,[clipped]),[line],Color.White,line);
            Check(Math.Abs(observed.GlyphHeightPixels-full.GlyphHeightPixels)<.01
                && Math.Abs(observed.EstimatedFontSizePixels!.Value-full.EstimatedFontSizePixels!.Value)<.01,
                "A CTC edge cutting a terminal glyph changed its recovered source typography.");
            Check(Near(observed.ForegroundColor,Color.FromArgb(45,45,45),20),
                "Completing a cut terminal glyph imported a separated neighboring word.");
            evidence.Add(new{Case="ctc-cut-terminal-glyph",Full=full,Observed=observed});
        }
        using(var source=Draw([("detection",20f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("flagged",20f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("immediately",20f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("recording",20f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var clean=Words(source,line);
            using(var graphics=Graphics.FromImage(source))
            using(var font=new Font("Segoe UI",20,FontStyle.Regular,GraphicsUnit.Pixel))
            using(var ink=new SolidBrush(Color.FromArgb(45,45,45)))
                foreach(var word in line.Words)
                    graphics.DrawString(word.Text,font,ink,(float)word.Bounds.Left,
                        (float)word.Bounds.Top+27,StringFormat.GenericTypographic);
            var paddedWords=line.Words.Select(word=>word with {Bounds=new(word.Bounds.Left,
                word.Bounds.Top,word.Bounds.Width,36)}).ToArray();
            var parent=line with {Bounds=new(line.Bounds.Left,line.Bounds.Top,line.Bounds.Width,36),Words=paddedWords};
            var next=line with {Bounds=new(line.Bounds.Left,line.Bounds.Top+27,line.Bounds.Width,36)};
            var styles=paddedWords.Select(word=>SourceVisualStyleEstimator.EstimateWordStyle(source,
                new(word.Text,word.Bounds,[word]),[parent,next],Color.White,parent)).ToArray();
            var cleanLine=SourceVisualStyleEstimator.Estimate(source,line,[line,next],Color.White);
            var paddedLine=SourceVisualStyleEstimator.Estimate(source,parent,[parent,next],Color.White);
            Check(Math.Abs(paddedLine.GlyphHeightPixels-cleanLine.GlyphHeightPixels)<=1,
                "Overlapping OCR padding inflated the parent source line's glyph height.");
            Check(styles.Zip(clean).All(pair=>Math.Abs(pair.First.GlyphHeightPixels-pair.Second.GlyphHeightPixels)<=1),
                "Overlapping OCR word padding imported ink from the next source baseline.");
            Check(styles.All(style=>style.FontWeight==SourceFontWeight.Normal),
                "Overlapping OCR word padding fabricated a heavier source font.");
            evidence.Add(new{Case="overlapping-word-baselines",Clean=clean,Styles=styles});
        }
        using(var source=new Bitmap(220,100))
        {
            using(var graphics=Graphics.FromImage(source))
            using(var font=new Font("Segoe UI",24,FontStyle.Regular,GraphicsUnit.Pixel))
            using(var fill=new SolidBrush(Color.FromArgb(29,155,240)))
            {
                graphics.Clear(Color.FromArgb(15,15,15));
                graphics.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
                graphics.FillRectangle(fill,18,19,184,50);
                using var centered=(StringFormat)StringFormat.GenericTypographic.Clone();
                centered.Alignment=StringAlignment.Center;
                graphics.DrawString("Subscribe",font,Brushes.White,110,29,centered);
            }
            var line=new OcrTextBlock("Subscribe",new PixelRect(18,19,184,50),[]);
            var style=SourceVisualStyleEstimator.Estimate(source,line,[line],Color.FromArgb(15,15,15));
            Check(Near(style.ForegroundColor,Color.White,20),
                "A button fill became the text foreground against its outside page backing.");
            Check(style.GlyphHeightPixels<35,"A filled button became a full-height source glyph.");
            Check(style.Alignment==SourceTextAlignment.Center,
                "A centered colored-button label lost its symmetric interior gutters.");
            evidence.Add(new{Case="colored-button-substrate",Style=style});
        }
        foreach(var size in new[] { 18f, 24f, 36f, 48f })
        using(var source=Draw([("is",size,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("jig",size,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("tall",size,FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var styles=Words(source,line);
            Check(styles.All(style=>style.FontWeight==SourceFontWeight.Normal),
                $"Detached dots fabricated a heavier source font at {size}px.");
            Check(styles.Max(style=>style.EstimatedFontSizePixels!.Value)
                /styles.Min(style=>style.EstimatedFontSizePixels!.Value)<1.2,
                $"Detached dots changed the source font size at {size}px.");
            evidence.Add(new{Case="detached-marks",Size=size,Styles=styles});
        }
        using(var source=Draw([("Quiet",24f,FontStyle.Regular,gray)],out var line))
        {
            // A single darker noise pixel must not recolor pale source text.
            source.SetPixel((int)line.Bounds.Left+1,(int)line.Bounds.Top+1,Color.Black);
            var style=Words(source,line).Single();
            Check(Near(style.ForegroundColor,gray,18),"Pale gray ink was replaced by contrast correction or dark noise.");
            evidence.Add(new{Case="pale-gray-with-noise",Style=style});
            source.Save(Path.Combine(output,"pale-gray-source.png"));
        }
        using(var source=Draw([("Keep",20f,FontStyle.Regular,Color.FromArgb(40,40,40)),
            ("RED",36f,FontStyle.Bold,Color.FromArgb(195,45,50)),
            ("readable",20f,FontStyle.Regular,Color.FromArgb(40,40,40))],out var line))
        {
            var region=VisualTextRegionBuilder.Build([line],source).Single();
            var styles=Words(source,line);
            Check(Near(styles[1].ForegroundColor,Color.FromArgb(195,45,50),18),"A true red phrase lost its source color.");
            Check(styles[1].EstimatedFontSizePixels>styles[0].EstimatedFontSizePixels*1.4,
                "A true mixed-size phrase was flattened.");
            Check(styles[1].FontWeight>styles[0].FontWeight,"A true bold phrase lost its measured weight difference.");
            Check(region.SourceStyleSpans.Count>=3,"A true mixed-style sentence lost its source spans.");
            source.Save(Path.Combine(output,"mixed-ink-source.png"));
            evidence.Add(new{Case="mixed",Styles=styles,Spans=region.SourceStyleSpans});
        }
        using(var source=Draw([("Save",28f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("tall",28f,FontStyle.Italic,Color.FromArgb(45,45,45)),
            ("a",28f,FontStyle.Regular,Color.FromArgb(45,45,45)),
            ("this",28f,FontStyle.Regular,Color.FromArgb(45,45,45))],out var line))
        {
            var region=VisualTextRegionBuilder.Build([line],source).Single();
            Check(region.SourceStyleSpans.Any(span=>span.Text=="tall" && span.Style.IsItalic),
                "Independent consistent italic glyphs lost their local source span.");
            Check(region.SourceStyleSpans.Where(span=>span.Text!="tall").All(span=>!span.Style.IsItalic),
                "Upright asymmetric glyphs acquired an italic source span.");
            var request=VisualTranslationRequestFactory.Create([region],"zh",DeepSeekModels.Flash).Single();
            var result=new TranslationResult(true,"Keep tall readable.","controlled-alignment") {
                TextAlignments=[new(5,4,5,4)]};
            var resolution=TranslationStyleResolver.Resolve(region,request,result);
            Check(resolution.Runs.Any(run=>run.Start==5 && run.Length==4 && run.Style.IsItalic),
                "A validated local italic span did not reach its aligned target run.");
            var layout=new TranslationTextLayout(true,28,36,SourceFontWeight.Normal,
                SourceFontCategory.SansSerif,false,SourceTextAlignment.Left,0,"Segoe UI") {
                StyleRuns=resolution.Runs};
            var italicShape=TranslationTextLayoutPolicy.Format(result.Text,800,layout,
                System.Windows.Media.Brushes.Black).BuildGeometry(new System.Windows.Point());
            // GeometryGroup.ToString() is only its type name, not its glyph
            // outlines. Compare actual flattened path coordinates instead.
            var italicGeometry=italicShape.GetFlattenedPathGeometry().ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            var upright=layout with {StyleRuns=resolution.Runs.Select(run=>run with {
                Style=run.Style with {IsItalic=false}}).ToArray()};
            var uprightShape=TranslationTextLayoutPolicy.Format(result.Text,800,upright,
                System.Windows.Media.Brushes.Black).BuildGeometry(new System.Windows.Point());
            var uprightGeometry=uprightShape.GetFlattenedPathGeometry().ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            Check(italicGeometry!=uprightGeometry,"A validated italic target run did not change actual render geometry.");
            Console.WriteLine($"ITALIC_GEOMETRY_ORACLE type={italicShape.GetType().Name} rawEqual={italicShape.ToString()==uprightShape.ToString()} pathEqual={italicGeometry==uprightGeometry}");
            source.Save(Path.Combine(output,"local-italic-source.png"));
            evidence.Add(new{Case="local-italic",Spans=region.SourceStyleSpans,Runs=resolution.Runs});
        }
        File.WriteAllText(Path.Combine(output,"source-ink-style-evidence.json"),JsonSerializer.Serialize(evidence,
            new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("SOURCE_INK_STYLE_STABILITY_TESTS_PASSED");
    }
    private static IReadOnlyList<SourceVisualStyle> Words(Bitmap source,OcrTextBlock line)=>line.Words.Select(word=>
        SourceVisualStyleEstimator.Estimate(source,new(word.Text,word.Bounds,[word]),[line],Color.White)).ToArray();
    private static Bitmap Draw((string Text,float Size,FontStyle Weight,Color Color)[] parts,out OcrTextBlock line)
    {
        var bitmap=new Bitmap(1100,140);
        using var graphics=Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        var words=new List<OcrWord>();
        var x=20f;
        foreach(var part in parts)
        {
            using var font=new Font("Segoe UI",part.Size,part.Weight,GraphicsUnit.Pixel);
            using var brush=new SolidBrush(part.Color);
            var width=graphics.MeasureString(part.Text,font,int.MaxValue,StringFormat.GenericTypographic).Width;
            var ascent=font.Size*font.FontFamily.GetCellAscent(part.Weight)/font.FontFamily.GetEmHeight(part.Weight);
            var y=90-ascent;
            graphics.DrawString(part.Text,font,brush,x,y,StringFormat.GenericTypographic);
            words.Add(new(part.Text,new(x,y,width,font.GetHeight(graphics))));
            x+=width+part.Size*.3f;
        }
        var left=words.Min(word=>word.Bounds.Left)-1;
        var top=words.Min(word=>word.Bounds.Top)-1;
        var right=words.Max(word=>word.Bounds.Right)+1;
        var bottom=words.Max(word=>word.Bounds.Bottom)+1;
        line=new(string.Join(' ',parts.Select(part=>part.Text)),new(left,top,right-left,bottom-top),words);
        return bitmap;
    }
    private static bool Near(Color a,Color b,double tolerance)=>Math.Sqrt(Math.Pow(a.R-b.R,2)+Math.Pow(a.G-b.G,2)+Math.Pow(a.B-b.B,2))<=tolerance;
    private static void Check(bool value,string message) {if(!value) throw new InvalidOperationException(message);}
}
