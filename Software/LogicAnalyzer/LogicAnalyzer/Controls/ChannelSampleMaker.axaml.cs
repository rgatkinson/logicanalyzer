using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LogicAnalyzer.Classes;
using LogicAnalyzer.Dialogs;
using LogicAnalyzer.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using static SignalDescriptionLanguage.SDLParser;

namespace LogicAnalyzer.Controls
{
    public partial class ChannelSampleMaker : UserControl
    {
        TokenizedSDL? sdl;
        public TokenizedSDL? SDL { get { return sdl; } set { sdl = value; GenerateImage(); } }

        int totalSamples = 0;
        public int TotalSamples { get { return totalSamples; } set { totalSamples = value; GenerateImage(); }  }

        // The most samples the SDL may generate, the device's buffer size: a longer one is refused before its samples are
        // generated, as a huge repeat count hung the GUI or ran it out of memory (F185)
        public int MaxSamples { get; set; } = int.MaxValue;

        // Why the last generation failed, or null (F184)
        string? sampleError;

        RenderTargetBitmap? renderTarget;

        int channel;
        public int Channel 
        { 
            get { return channel; } 
            set { channel = value; lblChannelNo.Text = $"Channel {channel + 1}"; GenerateImage(); } 
        }

        string? channelName;
        public string? ChannelName 
        {
            get { return channelName; }
            set { channelName = value; lblChannelName.Text = channelName; }
        }

        public bool[]? Samples { get { return GenerateSamples(); } }

        public ChannelSampleMaker()
        {
            InitializeComponent();
            brdImage.PointerReleased += ImgSignal_PointerReleased;
        }

        private async void ImgSignal_PointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
        {
            if(e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left)
            {
                var owner = this.Parent.Parent.Parent.Parent as Window;
                var dlg = new SignalComposerDialog();
                dlg.SDL = sdl;
                dlg.MaxSamples = MaxSamples;
                await dlg.ShowDialog(owner);

                var previous = sdl;
                SDL = dlg.SDL;

                // The error is shown, and the previous signal kept: the exception ended the process from this async void
                // handler (F184)
                if (sampleError != null)
                {
                    string error = sampleError;
                    SDL = previous;

                    if (owner != null)
                        await owner.ShowError("Invalid signal", $"Cannot generate the samples of this signal: {error}");
                }
            }
        }

        private bool[]? GenerateSamples()
        {
            bool[]? samples;
            sampleError = null;

            // Caught, as ToSamples throws on an SDL it cannot generate, such as one longer than MaxSamples (F184, F185)
            try
            {
                samples = sdl?.ToSamples(null, MaxSamples);
            }
            catch (Exception ex)
            {
                sampleError = ex.Message;
                return null;
            }

            if (samples == null || samples.Length == 0)
                return null;

            if (samples.Length < totalSamples)
            {
                List<bool> buf = new List<bool>();
                buf.AddRange(samples);
                bool[] extra = new bool[totalSamples - samples.Length];
                Array.Fill(extra, samples.Last());
                buf.AddRange(extra);
                samples = buf.ToArray();

            }
            else if (samples.Length > totalSamples)
                samples = samples.Take(totalSamples).ToArray();

            return samples;
        }

        private void GenerateImage()
        {
            bool[]? samples = GenerateSamples();

            if (renderTarget != null)
            {
                imgSignal.Source = null;
                renderTarget.Dispose();
                renderTarget = null;
            }

            renderTarget = new RenderTargetBitmap(new PixelSize(630, 46));

            if (samples == null || samples.Length == 0)
                return;


            double sampleWidth = 630.0 / samples.Length;
            bool currentValue = samples[0];
            double currentX = 0;
            int high = 6;
            int low = 40;

            using (var context = renderTarget.CreateDrawingContext())
            {
                var pen = GraphicObjectsCache.GetPen(AnalyzerColors.GetColor(channel), 1);
                for (int buc = 0; buc < samples.Length; buc++)
                {
                    if (samples[buc] != currentValue)
                        context.DrawLine(pen, new Point(currentX, high), new Point(currentX, low));

                    currentValue = samples[buc];

                    if (currentValue == true)
                        context.DrawLine(pen, new Point(currentX, high), new Point(currentX + sampleWidth, high));
                    else
                        context.DrawLine(pen, new Point(currentX, low), new Point(currentX + sampleWidth, low));

                    currentX += sampleWidth;
                }
            }


            imgSignal.Source = renderTarget;
        }
       
    }
}
