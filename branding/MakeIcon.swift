import Foundation
import CoreGraphics
import ImageIO

// Vector master for the two platform icon formats. Run from the branding directory.
func render(_ pixels: Int, inset: CGFloat) throws -> Data {
    let rgb = CGColorSpaceCreateDeviceRGB()
    let ctx = CGContext(data:nil,width:pixels,height:pixels,bitsPerComponent:8,bytesPerRow:0,space:rgb,bitmapInfo:CGImageAlphaInfo.premultipliedLast.rawValue)!
    func color(_ n: Int) -> CGColor {
        CGColor(red:CGFloat(n >> 16)/255, green:CGFloat((n >> 8) & 255)/255, blue:CGFloat(n & 255)/255, alpha:1)
    }
    let scale = CGFloat(pixels)/1024
    ctx.scaleBy(x:scale,y:scale)
    ctx.translateBy(x:inset,y:inset)
    ctx.scaleBy(x:1-inset/512,y:1-inset/512)
    func rounded(_ x:CGFloat,_ y:CGFloat,_ w:CGFloat,_ h:CGFloat,_ radius:CGFloat) -> CGPath {
        CGPath(roundedRect:CGRect(x:x,y:y,width:w,height:h),cornerWidth:radius,cornerHeight:radius,transform:nil)
    }
    func fill(_ path:CGPath,_ hex:Int) {
        ctx.addPath(path); ctx.setFillColor(color(hex)); ctx.fillPath()
    }
    ctx.addPath(rounded(0,0,1024,1024,224)); ctx.clip()
    let gradient = CGGradient(colorsSpace:rgb,colors:[color(0x097977),color(0x09233f)] as CFArray,locations:[0,1])!
    ctx.drawLinearGradient(gradient,start:CGPoint(x:150,y:1024),end:CGPoint(x:760,y:0),options:[])
    let page = CGMutablePath()
    page.move(to:CGPoint(x:314,y:885));page.addLine(to:CGPoint(x:604,y:885))
    page.addLine(to:CGPoint(x:802,y:687));page.addLine(to:CGPoint(x:802,y:233))
    page.addQuadCurve(to:CGPoint(x:710,y:141),control:CGPoint(x:802,y:141))
    page.addLine(to:CGPoint(x:314,y:141))
    page.addQuadCurve(to:CGPoint(x:222,y:233),control:CGPoint(x:222,y:141))
    page.addLine(to:CGPoint(x:222,y:793))
    page.addQuadCurve(to:CGPoint(x:314,y:885),control:CGPoint(x:222,y:885))
    fill(page,0xf2fcff)
    let fold = CGMutablePath()
    fold.move(to:CGPoint(x:604,y:885)); fold.addLine(to:CGPoint(x:604,y:751))
    fold.addQuadCurve(to:CGPoint(x:668,y:687),control:CGPoint(x:604,y:687))
    fold.addLine(to:CGPoint(x:802,y:687));fill(fold,0x80e8d0)
    fill(rounded(305,668,200,65,21),0x105264)
    fill(rounded(305,297,409,81,22),0x0b344c)
    fill(rounded(130,449,764,139,38),0x0b344c)
    fill(rounded(151,471,722,97,26),0x48f3bf)
    let data = NSMutableData()
    let dest = CGImageDestinationCreateWithData(data,"public.png" as CFString,1,nil)!
    CGImageDestinationAddImage(dest,ctx.makeImage()!,nil)
    guard CGImageDestinationFinalize(dest) else { throw CocoaError(.fileWriteUnknown) }
    return data as Data
}
let base=URL(fileURLWithPath:FileManager.default.currentDirectoryPath)
let folder=base.appendingPathComponent("Community.iconset")
try FileManager.default.createDirectory(at:folder,withIntermediateDirectories:true)
for size in [16,32,128,256,512] {
    for zoom in [1,2] {
        let name="icon_\(size)x\(size)"+(zoom==2 ? "@2x":"")+".png"
        try render(size*zoom,inset:96).write(to:folder.appendingPathComponent(name))
    }
}
let sizes=[16,24,32,48,64,128,256]
var header=Data([0,0,1,0,UInt8(sizes.count),0]), images=Data()
for n in sizes {
    let image=try render(n,inset:0)
    let edge=UInt8(truncatingIfNeeded:n)
    header.append(contentsOf:[edge,edge,0,0,1,0,32,0])
    for number in [image.count,6+16*sizes.count+images.count] {
        var value=UInt32(number).littleEndian
        withUnsafeBytes(of:&value){ header.append(contentsOf:$0) }
    }
    images.append(image)
}
try (header+images).write(to:base.appendingPathComponent("Community.ico"))
func bigEndian(_ n: Int) -> Data {
    var v = UInt32(n).bigEndian
    return withUnsafeBytes(of: &v) { Data($0) }
}
var icns = Data()
for (id,size) in [("icp4",16),("icp5",32),("icp6",64),("ic07",128),("ic08",256),("ic09",512),("ic10",1024),("ic11",32),("ic12",64),("ic13",256),("ic14",512)] {
    let image = try render(size,inset:96)
    icns.append(Data(id.utf8))
    icns.append(bigEndian(image.count+8))
    icns.append(image)
}
try (Data("icns".utf8)+bigEndian(icns.count+8)+icns).write(to:base.appendingPathComponent("Community.icns"))
