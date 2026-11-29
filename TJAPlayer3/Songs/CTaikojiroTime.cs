using System;
using System.Collections.Generic;

namespace TJAPlayer3
{
    /// <summary>
    /// HBSCROLL(#HBSCROLL/#BMSCROLL)譜面用に、太鼓さん次郎(ver2.92)と同じ方法で時刻を計算する。
    /// (Tatelier の TaikojiroTime の移植)
    /// </summary>
    /// <remarks>
    /// 太鼓さん次郎は、音符・BPMCHANGE・小節の時刻を「基準点からの経過時間を整数msへ切り捨てて足す」
    /// ことを繰り返して求めるため、BPMCHANGEが非常に多い譜面では正確な時刻から大きくずれていく。
    /// HBSCROLL譜面はこの時刻で曲と合うように作られているため、HBSCROLL譜面では
    /// 判定・表示ともにこの時刻を使う。
    ///
    /// 基準点の規則:
    /// ・音符/BPMCHANGEの時刻 = 基準点の時刻 + 切り捨て(基準点からの正確な経過時間) + 基準点以降のDELAY
    ///   基準点は「同じ小節内の直前の、小節の途中にあるBPMCHANGE」、無ければ「小節の開始」。
    /// ・小節の終わりの時刻 = 直前のBPMCHANGEの時刻 + 切り捨て(そのBPMCHANGEの小節の終わりまで)
    ///   + 切り捨て(それ以降の小節の長さの合計) + 直前のBPMCHANGE以降のDELAY
    /// ・時刻が負になる場合は0にする。
    /// ・#DELAYの長さは整数msへ切り捨てる。
    /// </remarks>
    internal class CTaikojiroTime
    {
        /// <summary>
        /// 時刻0(#START)に対応するTJAPlayer3の譜面上の時刻(ms)
        /// </summary>
        public readonly double db基準時刻;

        /// <summary>
        /// DELAYを含まない正確な経過時間(μs)
        /// </summary>
        decimal exactMicrosec = 0;

        int measureStart = 0;
        decimal measureStartExact = 0;

        bool hasMidEntry = false;
        int anchor = 0;
        decimal anchorExact = 0;

        /// <summary>
        /// 基準点(小節開始 or 小節途中のBPMCHANGE)以降の小節途中のDELAY(ms)
        /// </summary>
        int delaySinceAnchor = 0;

        /// <summary>
        /// 直前のBPMCHANGE以降のDELAY(ms)
        /// </summary>
        int delaySinceEntry = 0;

        int lastEntry = 0;
        decimal lastEntryExact = 0;
        bool lastEntryInMeasure = true;
        int lastEntryRemainder = 0;
        decimal lastEntryMeasureEndExact = 0;

        int charPos = 0;
        int currentMeasureChars = 1;
        int prevMeasureChars = 1;

        /// <summary>
        /// この小節で開始時刻が未確定の#DELAY
        /// </summary>
        List<CPendingDelay> pendingDelays = new List<CPendingDelay>();

        class CPendingDelay
        {
            public int BaseMillisec;
            public double BPM;
            public int Chars;
            public CDTX.CDELAY Output;
        }

        public CTaikojiroTime(double db基準時刻)
        {
            this.db基準時刻 = db基準時刻;
        }

        static int Truncate(decimal microsec)
        {
            // 1/3等の割り切れない値の計算誤差(1499.99999…等)で1ms小さくならないよう、
            // 切り捨ての前に十分小さい桁で丸める
            return (int)decimal.Truncate(decimal.Round(microsec / 1000m, 6));
        }

        /// <summary>
        /// 現在位置の時刻(ms、#STARTからの相対)
        /// </summary>
        public int Now
        {
            get
            {
                int t = hasMidEntry
                    ? anchor + Truncate(exactMicrosec - anchorExact)
                    : measureStart + Truncate(exactMicrosec - measureStartExact);
                t += delaySinceAnchor;
                return Math.Max(0, t);
            }
        }

        /// <summary>
        /// 現在位置の時刻(ms、TJAPlayer3の譜面上の時刻)
        /// </summary>
        public double Now絶対 => db基準時刻 + Now;

        /// <summary>
        /// 1文字分の正確な長さ(μs)
        /// </summary>
        public static decimal Get1文字の長さ(double bpm, double measureUpper, double measureLower, int chars)
        {
            try
            {
                return new decimal(60000000.0) * (new decimal(measureUpper) * 4) / new decimal(measureLower)
                    / (new decimal(bpm) * Math.Max(1, chars));
            }
            catch (Exception)
            {
                // BPM 0 等で計算できない場合は進めない
                return 0;
            }
        }

        /// <summary>
        /// 小節の開始
        /// </summary>
        /// <param name="chars">小節内の音符文字数</param>
        public void BeginMeasure(int chars)
        {
            measureStartExact = exactMicrosec;
            charPos = 0;
            hasMidEntry = false;
            currentMeasureChars = Math.Max(1, chars);
        }

        /// <summary>
        /// 音符文字1つ分進める
        /// </summary>
        public void AdvanceChar(decimal microsec)
        {
            exactMicrosec += microsec;
            charPos++;
        }

        /// <summary>
        /// BPMCHANGE
        /// </summary>
        public void OnBPMChange()
        {
            int t = Now;
            if (charPos != 0)
            {
                hasMidEntry = true;
                anchor = t;
                anchorExact = exactMicrosec;
            }
            lastEntry = t;
            lastEntryExact = exactMicrosec;
            lastEntryInMeasure = true;
            delaySinceAnchor = 0;
            delaySinceEntry = 0;
        }

        /// <summary>
        /// #DELAY
        /// </summary>
        /// <param name="sec">DELAYの秒数</param>
        /// <param name="bpm">現在のBPM</param>
        /// <param name="output">開始時刻(delay_start_time)を設定するDELAY情報</param>
        public void OnDelay(double sec, double bpm, CDTX.CDELAY output)
        {
            int duration = (int)(sec * 1000);
            if (duration == 0)
            {
                return;
            }

            // 開始時刻は小節の拍子が確定してから求める(太鼓さん次郎は小節全体を読んでから処理するため)
            pendingDelays.Add(new CPendingDelay()
            {
                BaseMillisec = charPos == 0 ? measureStart : Now,
                BPM = bpm,
                Chars = charPos == 0 ? prevMeasureChars : currentMeasureChars,
                Output = output,
            });

            if (charPos == 0)
            {
                // 小節の頭のDELAYは小節の開始時刻そのものをずらす
                measureStart += duration;
            }
            else
            {
                delaySinceAnchor += duration;
            }
            delaySinceEntry += duration;
        }

        /// <summary>
        /// 小節の終わり
        /// </summary>
        /// <param name="measureUpper">小節の拍子の分子</param>
        /// <param name="measureLower">小節の拍子の分母</param>
        public void EndMeasure(double measureUpper, double measureLower)
        {
            // 太鼓さん次郎は分母を符号なし整数として読む
            if (measureLower < 0)
            {
                measureLower += 4294967296.0;
            }
            double measureRatio = measureUpper / measureLower;

            // #DELAYの開始時刻: 太鼓さん次郎では「現在位置 + 5 - (拍子×4÷文字数×1拍の長さ)」
            // (小節の頭のDELAYでは文字数に前の小節のものを使う)
            foreach (var delay in pendingDelays)
            {
                int oneBeat = (int)(60.0 / delay.BPM * 1000.0);
                int step = (int)(measureRatio * 4 / delay.Chars * oneBeat);
                if (delay.Output != null)
                {
                    delay.Output.delay_start_time = db基準時刻 + (delay.BaseMillisec + 5 - step);
                }
            }
            pendingDelays.Clear();

            int end;
            if (lastEntryInMeasure)
            {
                lastEntryRemainder = Truncate(exactMicrosec - lastEntryExact);
                lastEntryMeasureEndExact = exactMicrosec;
                end = lastEntry + lastEntryRemainder + delaySinceEntry;
            }
            else
            {
                end = lastEntry + lastEntryRemainder + Truncate(exactMicrosec - lastEntryMeasureEndExact) + delaySinceEntry;
            }

            measureStart = Math.Max(0, end);
            delaySinceAnchor = 0;
            lastEntryInMeasure = false;
            prevMeasureChars = currentMeasureChars;
        }

        /// <summary>
        /// 複製(譜面分岐の開始時点の状態を保存するため)
        /// </summary>
        public CTaikojiroTime Clone()
        {
            var clone = (CTaikojiroTime)MemberwiseClone();
            clone.pendingDelays = new List<CPendingDelay>(pendingDelays);
            return clone;
        }
    }
}
