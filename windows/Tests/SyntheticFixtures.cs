using OpenMcdf;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class SyntheticFixtures
{
    internal static string Create(string root)
    {
        string dir=Directory.CreateDirectory(Path.Combine(root,"synthetic-"+Guid.NewGuid().ToString("N"))).FullName;
        foreach(bool word in new[]{true,false})
        {
            using var zip=ZipFile.Open(Path.Combine(dir,word?"doc.docx":"book.xlsx"),ZipArchiveMode.Create);
            void Part(string name,string xml) {
                using var stream=zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(xml));
            }
            const string rel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string links="http://schemas.openxmlformats.org/package/2006/relationships";
            const string sheet="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            string main=word?"word/document.xml":"xl/workbook.xml";
            string type=word?"wordprocessingml.document":"spreadsheetml.sheet";
            Part("[Content_Types].xml",$"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/{main}" ContentType="application/vnd.openxmlformats-officedocument.{type}.main+xml"/></Types>""");
            Part("_rels/.rels",$"""<Relationships xmlns="{links}"><Relationship Id="rId1" Type="{rel}/officeDocument" Target="{main}"/></Relationships>""");
            if(word) Part(main,"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body/></w:document>""");
            else {
                Part(main,$"""<workbook xmlns="{sheet}" xmlns:r="{rel}"><sheets><sheet name="Test" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                Part("xl/_rels/workbook.xml.rels",$"""<Relationships xmlns="{links}"><Relationship Id="rId1" Type="{rel}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
                Part("xl/worksheets/sheet1.xml",$"""<worksheet xmlns="{sheet}"><sheetData/></worksheet>""");
            }
        }
        // Minimal Word main story with one Unicode piece for the fallback reader.
        const string text="test@example.invalid";
        byte[] wordBytes=new byte[4096], table=new byte[21];
        void Put(int pos,int n)=>BitConverter.GetBytes(n).CopyTo(wordBytes,pos);
        Put(0,0x00c1a5ec); Put(34,4); Put(48,text.Length); Put(52,34); Put(322,table.Length);
        Encoding.Unicode.GetBytes(text).CopyTo(wordBytes,1024);
        table[0]=2;table[1]=16;table[9]=(byte)text.Length;table[16]=4;
        using(var storage=RootStorage.Create(Path.Combine(dir,"legacy.doc"))) {
            using(var doc=storage.CreateStream("WordDocument")) doc.Write(wordBytes);
            using(var t=storage.CreateStream("0Table")) t.Write(table);
        }
        return dir;
    }
    internal static void Legacy(string dir,string password)
    {
        string id=Guid.NewGuid().ToString("N");
        byte[] body=JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,string>{{"EMAIL_1","demo@example.invalid"}});
        byte[] data=RandomNumberGenerator.GetBytes(44+body.Length);
        var key=Rfc2898DeriveBytes.Pbkdf2(password,data.AsSpan(0,16),600000,HashAlgorithmName.SHA256,32);
        using var aes=new AesGcm(key,16);
        aes.Encrypt(data.AsSpan(16,12),body,data.AsSpan(28,body.Length),data.AsSpan(28+body.Length),Encoding.ASCII.GetBytes(id));
        CryptographicOperations.ZeroMemory(key);
        Directory.CreateDirectory(Path.Combine(dir,"Legacy"));
        File.WriteAllBytes(Path.Combine(dir,"Legacy",id+".map"),data);
    }
}
