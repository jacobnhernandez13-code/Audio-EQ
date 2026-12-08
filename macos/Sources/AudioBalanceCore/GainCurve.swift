import Foundation

/// The shape of every volume slider: 0 to 200%, finer around 100% so the centre is easy
/// to hit while every value stays reachable, snapping at 25, 50, 100, 125 and 150%.
/// From SourceRow in PopupWindow.xaml.cs.
public enum GainCurve {
    private static let warpExponent = 1.8

    public static let snapGains: [Double] = [0.25, 0.5, 1.0, 1.25, 1.5]

    /// Slider position 0...1 to gain 0...2.
    public static func gain(forPosition position: Double) -> Double {
        let offset = (clamp(position, 0, 1) - 0.5) * 2   // -1...1
        let sign: Double = offset < 0 ? -1 : 1
        return clamp(1 + sign * pow(abs(offset), warpExponent), 0, 2)
    }

    public static func position(forGain gain: Double) -> Double {
        let difference = clamp(gain, 0, 2) - 1
        let sign: Double = difference < 0 ? -1 : 1
        let offset = sign * pow(abs(difference), 1 / warpExponent)
        return clamp(offset / 2 + 0.5, 0, 1)
    }

    /// Snaps to the nearest detent when close, otherwise rounds to 0.1%.
    public static func snap(_ gain: Double) -> Double {
        for point in snapGains where abs(gain - point) < 0.012 { return point }
        return (gain * 1000).rounded() / 1000
    }
}
